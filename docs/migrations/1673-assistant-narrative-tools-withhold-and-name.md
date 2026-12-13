# Migration — Phase 1673: the assistant's narrative tools serve a narrative with each refused citation withheld and named

> **Valid as of SDK 0.51.0.** This page records the release it shipped in; it is not rewritten as the API moves.

**Status:** additive in surface, a change in behaviour. `CitationDisclosure` (`ToolUp.Platform.Server`) gains
`markerRef` and `withhold`; nothing is removed or retyped, and `NarrativeTools.builtInTools` is unchanged. A
deployment whose assistant reads narratives that cite anything, or whose prompts read the tools' answers, should
read this page.

## What changes

The assistant's reading tools (`list_narratives`, `get_narrative`, `get_narrative_section`) treat a citation the
reader may not see as the report doors do. Until now they kept such a narrative back whole and answered as if it
did not exist.

1. **`list_narratives` lists every narrative in the caller's scope**, whatever its citations. It no longer judges
   the narratives it lists, so it returns up to `limit` entries again.
2. **`get_narrative` and `get_narrative_section` serve the narrative with each citation not cleared withheld and
   named.** Each citation is judged at the `FactToolResult` surface, each kind by the composed
   `ICitationDisclosureGate` (else a composed `IFactDisclosureGate`, judging Facts alone). A citation not cleared
   has its value replaced by the marker `[not disclosable under policy P]`, the markdown ends with a "Withheld
   values" section naming each withheld reference and its policy, and the answer carries a `withheld` list, one
   entry per withheld reference: `reference`, `policyRef` and `status` (the canonical refusal wording). Cleared
   citations are served in full. A section fetch judges and names only what that section cites.
3. **With no disclosure gate composed**, every citation is withheld and named under
   `FactDisclosureVerdict.NoDisclosureGateRef`, and the narrative is still listed and served.
4. **The policy a marker names** is the gate's policy, or why nothing could clear the citation: `unresolved` (no
   verdict, or a reference of no citable kind), `superseded`, `no-resolver:<kind>`, `no-session-verifier`.
5. **Unchanged.** A narrative outside the caller's scope reads as not found. `publish_narrative` still refuses a
   narrative any of whose citations is not cleared for the caller, at the tool-result surface and at
   `FactNarrativePublication`, and its refusal names no citation and no policy.
6. **One marker and one note.** `CitationDisclosure.withhold` builds the marker and the "Withheld values" note for
   the report doors and the assistant's tools alike; `ReportApiHandler.markerRef` forwards to
   `CitationDisclosure.markerRef`.

## Why

The narrative doors should give one answer about one narrative. The report API, the scheduled report, the export
bundle and the reporting tool served a narrative with its refused citations withheld and named; the assistant's
tools hid the whole narrative, so the model could not say that a value exists and is restricted.

## What to do

- **Prompts or code that read a `get_narrative` or `get_narrative_section` answer.** Read the new `withheld` list,
  and treat a `[not disclosable under policy P]` marker as a value the user may not see. The tool descriptions
  tell the model the same.
- **A deployment that relied on the tools hiding a narrative with a restricted citation.** The narrative is now
  listed and served with that citation withheld; no restricted value reaches the model.
