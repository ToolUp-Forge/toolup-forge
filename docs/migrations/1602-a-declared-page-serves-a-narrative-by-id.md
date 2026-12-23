# Migration — Phase 1602: a declared page serves a narrative by its stored id

> **Valid as of SDK 0.51.0.** This page records the release it shipped in; it is not rewritten as the API moves.

**Status:** breaking in source. `ServedNarrative.Capture` changes type from `string option` to
`NarrativeCapture option`, so a record literal that sets it no longer compiles. Added: the union
`NarrativeCapture` (`ByAddress` / `ById`), `NarrativeCapture.name`, and the reads
`PublicationRead.narrativeById` and `PublicationRead.narrativeByIdIn`. Nothing changes at run time for a page that
keeps the latest or the by-address form.

## What changes

A declared page states which of three forms it serves:

| Form | `Capture` | What the page serves |
|---|---|---|
| latest | `None` | the run's latest narrative, as before |
| by address | `Some(NarrativeCapture.ByAddress "date")` | the narrative published under the address the capture holds, as `Some "date"` did before |
| by stored id | `Some(NarrativeCapture.ById "id")` | the narrative stored under the id the capture holds |

The by-id form gives every published report an address of its own that does not move when a newer one is
published, including a narrative published before its run had an address. The id is the `NarrativeId` the store
assigned, written as `string id` writes it (lowercase and hyphenated).

The page reads through the same paths as the other two forms. On a `Publication` page that is
`PublicationRead.narrativeByIdIn`: the audience decides first, the store is read in the publishing scope, the
disclosure gate re-checks every cited fact, and the read is audited. On any other page the reader's own scope is
read once the audience admits the reader. An id stored in another scope, one of another run, one naming nothing
and one not well-formed all answer as a missing page does, and each is audited on a publication as
`nothing-published`. A reader the audience refuses is handed the page and refused by the handler, so no answer
says whether a narrative exists under the id.

Compose refuses a `ById` capture the page's route does not have, exactly as it refuses a `ByAddress` one.

## What to do

- **A `ServedNarrative` built by hand with `Capture = None`.** Nothing changes.
- **One built with `Capture = Some "date"`.** Write `Capture = Some(NarrativeCapture.ByAddress "date")`. The page
  behaves exactly as before.
- **Code that reads `served.Capture` as a capture name.** Use `served.Capture |> Option.map NarrativeCapture.name`.
- **A custom `DeclaredNarrativeRead`.** Its second argument is the value the page's capture holds, as before; it is
  an address or a stored id according to `served.Capture`.
- **A page that should serve one report for good.** Declare a route with a capture for the id, for example
  `reports/by-id/{id}`, and `Capture = Some(NarrativeCapture.ById "id")`. Link to it with the id the store
  returned when the narrative was published.

```fsharp skip=fragment
Narrative = Some {
    Run = "daily-trading-summary"
    Capture = Some(NarrativeCapture.ById "id")
    Body = fun _ document -> Narrative document
    PublishingPrincipal = Some "svc-publisher"
}
```
