# Migration — Phase 1674: published pages serve a narrative with each refused citation withheld and named

> **Valid as of SDK 0.51.0.** This page records the release it shipped in; it is not rewritten as the API moves.

**Status:** breaking, in source and in behaviour. `PublicationNarrative.Withheld` is gone. `PublicationNarrative.Served`
gains a third field, `withheld: (string * CitationVerdict) list`, and its `document` is now the narrative as the reader
may read it. The signatures of `PublicationRead.latestNarrative`, `narrativeById`, `latestNarrativeIn` and
`narrativeByIdIn` do not change. Before this release a published page withheld the whole narrative when any citation
was refused. It now serves the narrative with each refused citation withheld and named. The report doors and the
assistant's narrative tools already work this way.

## What breaks, and for whom

- **Code that matches on `PublicationNarrative`.** A match naming `Withheld` no longer compiles. A match on
  `Served(id, document)` no longer compiles either, because the case has three fields. Code that only reads a served
  document through `DeclaredPages`, or through `latestNarrativeIn` / `narrativeByIdIn` and passes `Served` through to a
  page body, changes only its pattern.
- **A page that showed its own body when a narrative was withheld.** A reader the audience admits used to get the
  page's fallback body (the narrative was withheld whole). That reader now gets the narrative. Each refused value is
  replaced by the marker naming its policy (`[not disclosable under policy <ref>]`), and the narrative ends with a
  "Withheld values" section naming each withheld citation and why, never its value.
- **Readers of the audit trail.** The event types and outcomes do not change. `PublicationNarrativeRead` with outcome
  `read` is a read that withheld nothing. `PublicationWithheld` with outcome `withheld` is a read that withheld
  something; its detail names each withheld citation with its policy or reason. A `PublicationWithheld` row now means
  the narrative was served with those citations withheld, not that the narrative was withheld whole.

## What changes

Once the page's audience admits the reader, every citation the narrative carries is judged at
`FactNarrativePublication` as before (see `docs/migrations/1644-published-pages-judge-every-citation-kind.md`). Each
citation that is not `Disclosable` is withheld through `CitationDisclosure.withhold`. That is the function the report
doors and the assistant's narrative tools use, so every door writes the same marker and the same note.

| Case | Before | Now |
|---|---|---|
| every citation cleared, or nothing cited | `Served(id, document)` | `Served(id, document, [])`, the narrative as stored |
| a citation refused, of a kind no resolver judges, with no verdict, or reading as no citation | `Withheld denied` | `Served(id, redacted, withheld)` |
| no gate composed | `Withheld`, every citation under `no-disclosure-gate` | `Served`, every citation withheld under `no-disclosure-gate` |
| the publishing scope did not resolve, or names another scope | `Withheld`, every citation `Unresolved` | `Served`, every citation withheld as `unresolved` |
| the audience refuses the reader | `Refused` | `Refused`, unchanged |
| nothing published | `NothingPublished` | `NothingPublished`, unchanged |

The reader still never gains the publishing scope, and a page that is not a publication reads the reader's own scope
exactly as before.

## What a matcher must change

```fsharp skip=fragment
// Before
match outcome with
| PublicationNarrative.Served(id, document) -> render document
| PublicationNarrative.Withheld denied -> renderFallback denied
| PublicationNarrative.NothingPublished -> renderEmpty ()
| PublicationNarrative.Refused decision -> refuse decision

// Now
match outcome with
| PublicationNarrative.Served(id, document, withheld) -> render document // already carries the markers and the note
| PublicationNarrative.NothingPublished -> renderEmpty ()
| PublicationNarrative.Refused decision -> refuse decision
```

- Render `document` as it comes. Do not re-insert a withheld value; the value is not in it.
- Use `withheld` where you showed the refused citations. Each entry is the reference as the narrative writes it and its
  `CitationVerdict`; `CitationDisclosure.markerRef` gives the policy ref its marker names, and
  `CitationDisclosure.describe` the wording the audit uses.
- If a page must still refuse to serve a narrative with anything withheld, test `not (List.isEmpty withheld)` and
  show your fallback body. That is a choice for the page, and the read no longer makes it for you.
