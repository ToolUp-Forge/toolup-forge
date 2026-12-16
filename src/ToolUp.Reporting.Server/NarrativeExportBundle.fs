// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

/// The gated entry points to the chart export bundle.
///
/// [`ChartExportBundle.ofDocument`](../ToolUp.Reporting.Core/ChartExportBundle.fs)
/// is pure and knows nothing about egress policy, which is right for a
/// Core function and wrong for the surface a deployment calls. A bundle
/// leaves the deployment: it carries the document's prose, its quoted
/// numbers, and rendered pictures of its series, to a tier whose whole
/// job is to publish them. That is the same egress event a rendered
/// report is, so it goes through the same door.
///
/// Concretely: both entry points run the report handler's own `FactExport`
/// export door — called rather than reproduced — and pair the artifacts with
/// the DISCLOSED document. Two consequences worth stating because they are
/// the point:
///
///   * a citation this principal may not egress, of any kind, is redacted in
///     the bundle's document exactly as it would be in a rendered report, and
///     the withheld-values note travels with it, so the export tier cannot
///     re-publish what the door refused;
///   * the bundle's keys index its own (disclosed) document, so the
///     pairing a consumer relies on holds after the door ran, not before
///     it.
///
/// There is no entry that serves a cited figure unjudged: with no gate,
/// `create` withholds every citation, as `ReportApiHandler.create` does.
module ToolUp.Reporting.NarrativeExportBundle

open ToolUp.Platform.Narrative
open ToolUp.Reporting
open ToolUp.Platform.Compose

/// Pair a document with its rendered chart artifacts, with no disclosure
/// gate — for a deployment that composes none. Nothing can clear a citation
/// for export, so every citation the document carries is withheld under
/// `FactDisclosureVerdict.NoDisclosureGateRef`, through the same door
/// `createWithDisclosureGate` runs, and the artifacts are paired with that
/// document. A document citing nothing is bundled exactly as
/// `ChartExportBundle.ofDocument` bundles it.
let create
    (wording: NarrativeNoteWording)
    (renderer: ChartArtifactRenderer)
    (document: NarrativeDocument)
    : Async<ChartExportBundle> =
    async {
        let! disclosed = ReportApiHandler.exportDoor wording None document
        return ChartExportBundle.ofDocument renderer disclosed
    }

/// Pair a document with its rendered chart artifacts, with the export door
/// engaged.
///
/// Every citation the document carries, of every kind, is judged through
/// the supplied citation gate at the `FactExport` surface BEFORE the
/// pairing: each one not cleared (refused, of a kind no resolver is composed
/// for, or given no verdict) is redacted to the policy-naming marker and a
/// withheld-values section is appended, and the artifacts are rendered from
/// — and keyed against — that disclosed document. `principal` is the
/// resolved caller the gate judges and audits against; resolve it upstream
/// alongside `scope`, as the report handler does.
///
/// A document citing nothing never consults the gate, so the async is the
/// only cost it pays.
let createWithDisclosureGate
    (wording: NarrativeNoteWording)
    (gate: ICitationDisclosureGate)
    (principal: string)
    (renderer: ChartArtifactRenderer)
    (scope: ToolUp.Platform.ResolvedScope)
    (document: NarrativeDocument)
    : Async<ChartExportBundle> =
    async {
        let! disclosed = ReportApiHandler.applyExportDisclosure wording gate principal scope document
        return ChartExportBundle.ofDocument renderer disclosed
    }