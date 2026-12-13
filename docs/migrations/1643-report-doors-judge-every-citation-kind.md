# Migration — Phase 1643: report rendering, scheduled reports and the export bundle judge every citation kind

> **Valid as of SDK 0.51.0.** This page records the release it shipped in; it is not rewritten as the API moves.

**Status:** breaking. Public functions of `ToolUp.Reporting.Server` take the citation gate
(`ICitationDisclosureGate`) where they took the fact gate (`IFactDisclosureGate`), `NarrativeExportBundle.create`
becomes asynchronous, and a report that cited a restricted figure of a kind other than a Fact now withholds it. Two
members are added to `CitationDisclosure` in `ToolUp.Platform.Server`. A deployment that composes a report door by
hand must read this page.

## What changes

Every report door now judges every citation a narrative carries, of every kind, by the gate that owns its kind: a
Fact, a calculation (`calc:`), a forecast (`fcst:`), a modelled fact (`mfact:`), a view point (`view:`), a
knowledge passage (`knowledge:`) and a session commitment (`session:`). Until now they asked the fact gate about
every reference as though it were a fact id, so a non-fact citation was either withheld from every reader or, under
a gate that gave it no verdict, served to every reader. The doors are:

- the report API (`ReportApiHandler.createWithDisclosureGate`, `create`, `resolveValuesFor`,
  `applyExportDisclosure`);
- the scheduled report, its file and its e-mail digest (`ReportSubscriptionJobDeps.Disclosure`);
- the chart export bundle (`NarrativeExportBundle.createWithDisclosureGate`, `create`);
- the reporting AI tool (`_platform.reporting.render_report`, in the turn and as a long render).

1. **Only a verdict that clears a citation serves it.** A citation the gate refuses is withheld under the policy
   the gate names. A citation of a kind no resolver is composed for, and a citation the gate gives no verdict for,
   are withheld too: before, a cited fact absent from the gate's answer was served. The withheld value is replaced
   by `[not disclosable under policy <ref>]`, and the report's "Withheld values" section names the reference
   ("Fact <id>" for a Fact, "Citation <reference>" for any other kind) and the ref, never the value.
   `ReportApiHandler.markerRef` gives the ref for a verdict: the gate's policy, `unresolved`,
   `no-resolver:<kind>`, `no-session-verifier` or `superseded`.
2. **The export bundle has no unjudged entry.** `NarrativeExportBundle.create`, the entry with no gate, now runs
   the export door and withholds every citation under `FactDisclosureVerdict.NoDisclosureGateRef`, as every other
   report door has since Phase 1642. It returns `Async<ChartExportBundle>`. A document citing nothing bundles
   exactly as `ChartExportBundle.ofDocument` bundles it.
3. **One rule for every door.** `CitationDisclosure.withheldIn` (in `ToolUp.Platform.Server`) is the judgement every
   narrative door now shares: the report doors, the publication page read and the assistant's narrative tools.
   `CitationDisclosure.composedIn services` is the gate each door reads from a deployment's services: the
   composed `ICitationDisclosureGate`, else a composed `IFactDisclosureGate` wrapped by
   `CitationDisclosure.ofFactGate` (Facts judged as before, every other kind withheld), else none.

A Fact is judged exactly as before: the fact tier's citation gate routes it to the fact gate. A narrative citing
nothing, and every value that is not a narrative, render as before.

## What to do

- **A deployment composing the fact tier.** The fact tier registers `ICitationDisclosureGate` beside
  `IFactDisclosureGate`. Pass it where you passed the fact gate:

  ```fsharp
  // Before
  ReportApiHandler.createWithDisclosureGate factGate principal templates registry storeBlob audit config scope
  // After
  ReportApiHandler.createWithDisclosureGate citationGate principal templates registry storeBlob audit config scope
  ```

  Read it with `CitationDisclosure.composedIn services` to take the fact gate as a fallback. The same change
  applies to `applyExportDisclosure`, `resolveValuesFor`, `NarrativeExportBundle.createWithDisclosureGate` and
  `ReportSubscriptionJobDeps.Disclosure` (`(ICitationDisclosureGate * string) option`). The reporting AI tool reads
  the gate itself.
- **A deployment with a fact gate and no citation gate.** Wrap it: `CitationDisclosure.ofFactGate factGate`. Facts
  render as before; every other kind is withheld until a gate that judges it is composed.
- **A caller of `NarrativeExportBundle.create`.** Await it (`let! bundle = NarrativeExportBundle.create renderer
  document`). Use `ChartExportBundle.ofDocument` only for a document that never leaves the deployment.
- **Code that inspects a rendered report.** A withheld non-fact citation is listed as `Citation <reference>`, and
  its marker names one of the refs above.
