# Migration — Phase 1642: report rendering withholds cited figures when no disclosure gate is composed

> **Valid as of SDK 0.51.0.** This page records the release it shipped in; it is not rewritten as the API moves.

**Status:** breaking in behaviour. One member is added to the public surface
(`FactDisclosureVerdict.NoDisclosureGateRef`, in `ToolUp.Platform.Core`); no signature changes. A deployment that
renders reports whose narrative values cite facts, and composes no fact-disclosure gate, must act.

## What changes

1. **With no disclosure gate composed, a rendered report withholds every figure its narratives cite.**
   `ReportApiHandler.create` (the handler with no gate) and `ReportApiHandler.resolveValuesFor` with
   `disclosure = None` passed a `NarrativeValue` to its renderer unchecked, whatever its facts' classification. Now
   nothing can clear a fact for `FactExport`, so every fact a narrative cites is withheld exactly as a denied fact is
   under a gate: its value is replaced by the policy-naming marker
   (`[not disclosable under policy no-disclosure-gate]`) and the report gains a "Withheld values" section naming
   each withheld fact and the policy ref, never the value. This reaches every path that renders through the
   handler:
   - the report API (`IReportApi.Render`), in every format, the structural `.docx` projection included;
   - the reporting AI tool (`_platform.reporting.render_report`), in the turn, and as a long render: the values the
     background job carries are withheld before they are queued, so the persisted payload never holds a cited
     figure;
   - a scheduled report's file (the subscription's attachment), which now agrees with its e-mail digest.
2. **The marker has one definition.** `FactDisclosureVerdict.NoDisclosureGateRef` (`"no-disclosure-gate"`) sits
   beside `IFactDisclosureGate`. `PublicationRead.NoDisclosureGateRef` and `SubscriptionDigest.NoDisclosureGateRef`
   remain, as literals that read it, so code naming either still compiles and the value is unchanged.

A narrative that cites no fact renders byte-for-byte as before, and so does every value that is not a narrative.
A composed gate decides exactly as before, and a long render whose gate cleared a figure still carries that figure
into the file: the job renders the values the door returned without judging them a second time.

## Why the default changes

A rendered report is a fact egress surface whether or not a gate is composed. Published pages and scheduled
digests already withheld every cited figure when no gate was composed; report rendering was the door that still
served them, so the same narrative was refused on a page and served in a `.docx`. Whether a fact may leave is a
disclosure decision, and only the gate can make one. Composing no gate still costs nothing (GP 13): no gate is
built and no check runs. The door only declines to serve what it cannot clear, as the others do.

## What to do

- **Reports whose narratives cite facts.** Compose the fact tier's disclosure gate (the fact tier registers
  `IFactDisclosureGate` when it is composed) and build the handler with `ReportApiHandler.createWithDisclosureGate`,
  with the policies the facts are classified under. A figure disclosable at `FactExport` renders again. The
  reporting AI tool reads the composed gate itself; a scheduled report takes it in
  `ReportSubscriptionJobDeps.Disclosure`.
- **Reports whose narratives cite no facts, and reports with no narrative values.** Nothing changes.
- **Code that inspects a rendered report.** A withheld entry whose policy is `no-disclosure-gate` means no gate was
  composed, not that a policy denied the fact. Name it as `FactDisclosureVerdict.NoDisclosureGateRef`.
