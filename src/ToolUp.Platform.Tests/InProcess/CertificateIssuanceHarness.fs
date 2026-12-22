// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.Platform.Tests.InProcess.CertificateIssuanceHarness

open System
open System.Text
open System.Text.Json
open Expecto
open ToolUp.Platform
open ToolUp.Facts.FactsAuditEvents
open ToolUp.Platform.Secrets
open ToolUp.Platform.BlobStorage
open ToolUp.ArtefactSigning
open Fuaran.Facts
open ToolUp.Facts
open ToolUp.Platform.Tests.Contracts
open ToolUp.Platform.Tests.KernelFixtures
open ToolUp.Platform.Infra
open ToolUp.Platform.Infra.Metrics
open ToolUp.Platform.Audit
open ToolUp.Platform.Testing

// A fact tier that issues grounding certificates, for the core cases and for the
// audit sinks' own.

let scopeA = "team-issuer"

let jsonOptions = ToolUp.Platform.Audit.AuditLog.AuditEventJson.options

let q2: TemporalExtent =
    period
        (DateTime(2026, 4, 1, 0, 0, 0, DateTimeKind.Utc))
        (DateTime(2026, 7, 1, 0, 0, 0, DateTimeKind.Utc))
        (Some "Q2-2026")

let draft metric inputHash value : FactDraft = {
    Subject = {
        Hierarchy = "geography"
        Path = [ "uk" ]
    }
    Metric = MetricRef metric
    Value = scalar value
    Period = q2
    Method = Computed("rollup", "1", "p0")
    Evidence = {
        ResultRef = None
        InputHashes = [ inputHash ]
        TriggerRef = None
    }
    Confidence = None
    Disclosure = Disclosure.Surfaceable
}

let keyId = "grounding-v1"

/// The collaborators an issuer needs, over a fresh store.
let substrate () =
    let events = InMemoryEventStore.InMemoryEventStore() :> IEventStore
    let store = BlobFactStore.create (InMemoryBlobStorage.InMemoryBlobStorage()) events
    let gate = FactDisclosureGate.create store events
    let lineage = LineageStore.EventStoreLineageStore(events) :> ILineageStore

    let graph =
        ProvenanceGraph.createWithFacts lineage (FactStoreEvidenceSource.create store)

    graph, store, gate, events

let seed (store: IFactStore) (scopeId: string) metric inputHash value = async {
    match! store.Assert(TestScope.resolved scopeId, draft metric inputHash value) with
    | Ok(f: Fact) -> return f.FactId
    | Error e -> return failtestf "seeding the fact store failed: %s" (FactStoreError.describe e)
}

let signerOver (secrets: ISecretStore) =
    DefaultArtefactSigner.createSystem secrets (NoOpAuditLog() :> IAuditLog) keyId Ed25519

let issued =
    function
    | Ok(c: GroundingCertificate) -> c
    | Error e -> failtestf "issue must succeed: %s" (CertificateError.describe e)