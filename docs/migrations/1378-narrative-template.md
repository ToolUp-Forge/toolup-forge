# Phase 1378 — a grounded narrative instantiates its module's template

> **Valid as of SDK 0.44.0.** This page records the release it shipped in; it is not rewritten as the API moves.

**What changes.** A `groundedNarrative` in a composition can name a narrative template its module publishes, instead of
carrying its own prompt and section plan. forge's composition profile moves to `server-app-host` 7.10 with the
optional member `template` (§P3.4), `<moduleId>/<templateId>`, and two rules: a narrative names only its own module's
templates (§P4.96, `narrative-template-foreign-module`), and the template resolves against the version of the module
the application composes, with every re-wording one it admits (§P4.97, `narrative-template-unresolved`). Every other
narrative rule (§P4.21–§P4.24) is checked on the narrative the template expands to.

**What breaks.** Nothing. No `ToolUp.*` package surface moves: the reduction expands a template into the same
`GroundedNarrativeDefinition` forge runs today and applies a re-wording with `GroundedNarrativeDefinition.reword`, so the
run, the grounding gate and the certificate are unchanged. A composition naming no template encodes byte for byte as
before and keeps its verdict at 7.10; without `template`, `prompt` and `sections` are required exactly as at 7.9.

## What stays the application's

The template is the module's prompt and section plan. Everything a deployment decides stays in the composition: the
display name, the title, the principal, the metrics and tables that enqueue the run, the tolerance triggers, the
cadence and `runsAs`, the page, the surface, the tags, whether it may conjecture, and the AI funding.

## Adopting

1. Confirm the module version the application composes publishes the template, and note its id and its section ids
   and headings.
2. Replace the narrative's `prompt` and `sections` with `template`, placed after `moduleId`:

   ```json
   {"kind":"groundedNarrative","displayName":"Daily insights","moduleId":"trade","template":"trade/daily-brief",
    "principal":"narrator","title":"Daily insights","dependsOnMetrics":["orders"],"tags":["daily"],
    "surface":"narrativePublication","onCommit":["trade.site"],"page":"insights","id":"daily-insights","children":[]}
   ```

3. To keep a wording of the application's own, keep `prompt`, and keep in `sections` only the sections whose guidance
   you re-word, each with the id and the heading the template gives it. Leave `sections` out when nothing is re-worded;
   an empty `sections` beside a template is `narrative-malformed`.

A re-wording never adds, removes, renames or reorders a section: a section the template does not declare, or one under
another heading, is refused as `narrative-template-unresolved`. When the application composes a new version of the
module, the template is resolved again against that version.

## Rolling back

Put the template's prompt and sections back on the narrative and drop `template`. The composition is then valid at 7.9
as well as 7.10.
