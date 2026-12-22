// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.AuditSinks.Tests.CertificateIssuanceLedgerTests

open System
open System.Text
open System.Text.Json
open Expecto
open ToolUp.Platform
open ToolUp.Facts.FactsAuditEvents
open ToolUp.Platform.Secrets
open ToolUp.Platform.BlobStorage
open ToolUp.Platform.AuditSinks.ChainedLedger
open ToolUp.Platform.AuditSinks.LedgerChain
open ToolUp.ArtefactSigning
open Fuaran.Facts
open ToolUp.Facts
open ToolUp.Platform.Tests.Contracts
open ToolUp.Platform.Tests.KernelFixtures
open ToolUp.Platform.Infra
open ToolUp.Platform.Infra.Metrics
open ToolUp.Platform.Audit
open ToolUp.Platform.Testing
open ToolUp.Platform.Tests.InProcess.CertificateIssuanceHarness

// Certificate issuance logged to a chained ledger: an issuance dropped from the
// stored bytes reads as not issued, against a chain the ledger itself reports as
// broken.

// ─── Chained-ledger plumbing (the Phase 658 half of the probe) ───────────

let private ledgerSettings: ChainedLedgerSettings = {
    Container = "audit-ledger"
    PathPrefix = Some "issuance"
}

let private newLedgerStorage (dir: string) =
    LocalFileStorage.LocalFileStorage(dir) :> IBlobStorage

let private segmentName (storage: IBlobStorage) = async {
    let! names = storage.List(ledgerSettings.Container, "issuance/records/")

    return
        names
        |> List.sortWith (fun a b -> String.CompareOrdinal(a, b))
        |> List.exactlyOne
}

let private readLines (storage: IBlobStorage) (name: string) = async {
    match! storage.Download(ledgerSettings.Container, name) with
    | Error message -> return failwithf "segment read failed: %s" message
    | Ok bytes ->
        return
            Encoding.UTF8.GetString bytes
            |> fun text -> text.Split '\n'
            |> Array.filter (String.IsNullOrWhiteSpace >> not)
            |> Array.toList
}

/// Rewrite the ledger's single segment through `transform` — the same
/// storage-level perturbation shape the 658 pack uses, so the probe
/// exercises the surface the sink writes through.
let private perturb (storage: IBlobStorage) (transform: string list -> string list) = async {
    let! name = segmentName storage
    let! lines = readLines storage name

    match!
        storage.Upload(ledgerSettings.Container, name, Encoding.UTF8.GetBytes(String.Join("\n", transform lines)))
    with
    | Ok _ -> return ()
    | Error message -> return failwithf "segment write failed: %s" message
}

/// An `IAuditLog` reading events back OUT of the ledger's stored records —
/// so the inclusion check below is answered by whatever bytes survive a
/// perturbation, not by an in-memory list the tamper never touched.
type private LedgerBackedAuditLog(storage: IBlobStorage) =
    interface IAuditLog with
        member _.Record(AuditScope.StreamKey _scopeId, _actor, _audit) = async { return Ok() }

        member _.GetAuditTrail(AuditScope.StreamKey scopeId, _dateRange, eventType) = async {
            let! name = segmentName storage
            let! lines = readLines storage name

            return
                lines
                |> List.map (fun line -> JsonSerializer.Deserialize<LedgerRecord>(line, jsonOptions))
                |> List.filter (fun r ->
                    r.ScopeId = scopeId
                    && (match eventType with
                        | None -> true
                        | Some wanted -> r.EventType = wanted))
                |> List.choose (fun r ->
                    match LedgerRecord.decodePayload<LedgerPayload> jsonOptions r with
                    | Ok payload -> Some payload.Event
                    | Error _ -> None)
                |> List.rev
        }

/// Deliver the recorded issuance rows into a real chained ledger.
let private writeToLedger (storage: IBlobStorage) (events: (string * AuditEvent) list) = async {
    let sink = create "issuance-ledger" ledgerSettings storage

    let batch =
        events
        |> List.mapi (fun i (scopeId, event) ->
            AuditEnvelope.create
                AuditSubject.unattributed
                scopeId
                (DateTime(2026, 8, 23, 10, 30, 0, DateTimeKind.Utc).AddSeconds(float i))
                event)

    match! sink.Deliver batch with
    | Ok() -> return ()
    | Error message -> return failwithf "ledger delivery failed: %s" message
}

let tests =
    testList "Phase 685 — certificate issuance transparency" [
        testCaseAsync "PROBE: an issuance dropped from a chained ledger reports not-issued, against a chain 658 flags"
        <| async {
            let secrets = Fakes.TestSecretStore() :> ISecretStore
            let signer = signerOver secrets
            let audit = TestAuditLog()
            let graph, store, gate, events = substrate ()

            let issuer =
                GroundingCertificate.createIssuerAudited graph store gate events (Some signer) audit

            let! keptId = seed store scopeA "revenue" "h1" 100m
            let! droppedId = seed store scopeA "margin" "h2" 42m
            let! laterId = seed store scopeA "volume" "h3" 7m

            let! keptResult = issuer.Issue(TestScope.resolved scopeA, "auditor", FactCertificate keptId, 5)
            let! droppedResult = issuer.Issue(TestScope.resolved scopeA, "auditor", FactCertificate droppedId, 5)
            let! _ = issuer.Issue(TestScope.resolved scopeA, "auditor", FactCertificate laterId, 5)
            let kept = issued keptResult
            let dropped = issued droppedResult

            let droppedDigest = GroundingCertificate.certificateDigest dropped.Body

            // All three issuances into a real chained ledger.
            //
            // The suppressed row is deliberately a MIDDLE one. Removing the
            // last record leaves the chain short of its own head pointer,
            // which the 658 verifier reports as an untrusted head — a real
            // finding, but a different one, and it would let this probe
            // claim the drop class without ever exercising it.
            use ledgerDir = TempDir.create "issuance-transparency"
            let storage = newLedgerStorage ledgerDir.Path
            let! trail = (audit :> IAuditLog).GetAuditTrail(AuditScope.shard scopeA, None, Some "CertificateIssued")
            do! writeToLedger storage (trail |> List.rev |> List.map (fun e -> scopeA, e))

            let ledgerLog =
                GroundingCertificate.auditTrailLog (LedgerBackedAuditLog(storage) :> IAuditLog)

            // Precondition: the ledger verifies and the target IS included.
            // A tamper probe whose "before" state was already wrong proves
            // nothing about the perturbation.
            match! verify ledgerSettings storage None with
            | Ok(LedgerVerified(count, _, _)) -> Expect.equal count 3L "all three issuance rows are on the chain"
            | Ok other -> failtestf "precondition: expected a verified ledger, got %A" other
            | Error error -> failtestf "precondition: ledger unreadable — %s" error

            match! GroundingCertificate.checkInclusion ledgerLog scopeA dropped with
            | CertificateIncluded _ -> ()
            | verdict ->
                failtestf
                    "precondition: the issuance must be included before the drop, got %s"
                    (CertificateInclusionVerdict.describe verdict)

            // Suppress the second issuance — exactly the act the log exists
            // to make visible.
            do! perturb storage (List.mapi (fun i line -> i, line) >> List.filter (fst >> (<>) 1) >> List.map snd)

            // (a) The 658 verifier positions it as a dropped record.
            match! verify ledgerSettings storage None with
            | Ok(LedgerBroken breakage) ->
                Expect.equal breakage.Kind DroppedRecord "the chain verifier names the suppression as a dropped record"
                Expect.equal breakage.Position 1L "and positions it where the issuance should have been"
            | Ok other -> failtestf "the suppression must break the chain, got %A" other
            | Error error -> failtestf "ledger unreadable — %s" error

            // (b) Reading the surviving rows, the suppressed certificate is
            // not on the log — while the one that was left alone still is.
            match! GroundingCertificate.checkInclusionOfDigest ledgerLog scopeA droppedDigest with
            | CertificateNotIssued -> ()
            | verdict ->
                failtestf
                    "the suppressed issuance must read as not-issued, got %s"
                    (CertificateInclusionVerdict.describe verdict)

            match! GroundingCertificate.checkInclusion ledgerLog scopeA kept with
            | CertificateIncluded _ -> ()
            | verdict ->
                failtestf
                    "the surviving issuance must still be included, got %s"
                    (CertificateInclusionVerdict.describe verdict)

            // (c) Which is why the two halves belong together: gated on the
            // chain's own verdict, the log declines to answer at all — the
            // suppression is reported against the LEDGER, not against the
            // certificate.
            let gated =
                GroundingCertificate.auditTrailLogWithIntegrity (LedgerBackedAuditLog(storage) :> IAuditLog) (fun () -> async {
                    match! verify ledgerSettings storage None with
                    | Ok(LedgerVerified _) -> return Ok()
                    | Ok(LedgerHeadUntrusted(_, _, signature)) ->
                        return Error(sprintf "ledger head untrusted: %A" signature)
                    | Ok(LedgerBroken breakage) ->
                        return Error(sprintf "%A at position %d" breakage.Kind breakage.Position)
                    | Error error -> return Error error
                })

            match! GroundingCertificate.checkInclusionOfDigest gated scopeA droppedDigest with
            | IssuanceLogUnverifiable reason ->
                Expect.stringContains reason "DroppedRecord" "the refusal carries the chain verifier's own class"
            | verdict ->
                failtestf
                    "against a flagged chain the log must refuse, not testify: %s"
                    (CertificateInclusionVerdict.describe verdict)
        }
    ]