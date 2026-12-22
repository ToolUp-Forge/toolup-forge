// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.Platform.Tests.InProcess.CertificateIssuanceTransparencyTests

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
open ToolUp.Platform.Tests.InProcess.CertificateIssuanceHarness

// ─── Phase 685 — certificate issuance transparency ───────────────────────
//
// A certificate has always verified in the holder's hand and been
// enumerable by nobody. This pack probes the property that closes the gap:
// every issuance appends one identifier-only row, an inclusion check reads
// that log back with THREE distinct verdicts, and the enumeration surface
// answers "what has this deployment certified".
//
// Two things are probed rather than argued, because both are the kind of
// claim that quietly stops being true:
//
//   * **offline verification is untouched.** The whole value of a
//     certificate is that it outlives access to the issuer, so a check that
//     needed the log would have taken more than it gave. The probe issues
//     the SAME certificate with and without a log and compares the sealed
//     bytes, rather than asserting that verification still passes — which
//     it would even if the bytes had moved.
//   * **not-found and log-unverifiable are different answers.** A
//     deployment can make an inconvenient inclusion query fail by breaking
//     its own ledger; if that read as "not issued", tampering would look
//     like evidence against the certificate. An integrity-gated log
//     refuses to answer at all; that a chained ledger positions the drop is
//     the audit-sink pack's to prove.

let private scopeB = "team-other"

/// A frozen clock, so two issuances of the same subject produce
/// byte-identical bodies and the byte-for-byte probe is measuring the
/// audit log rather than the wall clock.
let private frozen () =
    DateTime(2026, 8, 23, 10, 30, 0, DateTimeKind.Utc)

let tests =
    testList "Phase 685 — certificate issuance transparency" [

        testCaseAsync "an issuance appends ONE identifier-only row — digest, subject, key id, and no body"
        <| async {
            let secrets = Fakes.TestSecretStore() :> ISecretStore
            let signer = signerOver secrets
            let audit = TestAuditLog()
            let graph, store, gate, events = substrate ()

            let issuer =
                GroundingCertificate.createIssuerWithClockAudited
                    graph
                    store
                    gate
                    events
                    (Some signer)
                    (audit :> IAuditLog)
                    frozen

            let! factId = seed store scopeA "revenue" "h1" 100m
            let! result = issuer.Issue(TestScope.resolved scopeA, "auditor", FactCertificate factId, 5)
            let certificate = issued result

            let rows =
                audit.Events
                |> List.choose (function
                    | FactsAudit(CertificateIssued p) -> Some p
                    | _ -> None)

            let row =
                Expect.wantSome (List.tryExactlyOne rows) "exactly one issuance row is appended"

            Expect.equal
                row.Digest
                (GroundingCertificate.certificateDigest certificate.Body)
                "the row's digest is the one a holder recomputes from the bytes they hold"

            Expect.equal row.Subject factId "the row names the subject the certificate is rooted at"
            Expect.equal row.KeyId keyId "and the key the seal was made under"
            Expect.equal row.Seal GroundingCertificate.DetachedJwsSeal "the direct path is recorded as such"
            Expect.equal row.Format GroundingCertificate.Format "and the interchange format version"

            Expect.equal
                row.OccurredAt
                certificate.Body.IssuedAt
                "the row carries the CERTIFICATE's stamp, not a second clock"

            // No body. The certificate's chain went through the disclosure
            // predicate at the export surface; the audit row is a different
            // surface, and copying any of that content onto it would move
            // it somewhere the predicate never ran.
            let serialised = JsonSerializer.Serialize(row, jsonOptions)

            Expect.isFalse (serialised.Contains "rollup") "the row carries no method identity from the chain"
            Expect.isFalse (serialised.Contains "Fact") "nor any node kind — there are no nodes on it at all"
            Expect.isFalse (serialised.Contains "geography") "nor any subject-hierarchy content"
        }

        testCaseAsync "the issuance is found on the log — and a certificate from elsewhere is not"
        <| async {
            let secrets = Fakes.TestSecretStore() :> ISecretStore
            let signer = signerOver secrets
            let audit = TestAuditLog()
            let graph, store, gate, events = substrate ()

            let issuer =
                GroundingCertificate.createIssuerAudited graph store gate events (Some signer) audit

            let! factId = seed store scopeA "revenue" "h1" 100m
            let! result = issuer.Issue(TestScope.resolved scopeA, "auditor", FactCertificate factId, 5)
            let certificate = issued result

            let log = GroundingCertificate.auditTrailLog audit

            match! GroundingCertificate.checkInclusion log scopeA certificate with
            | CertificateIncluded issuance ->
                Expect.equal
                    issuance.Digest
                    (GroundingCertificate.certificateDigest certificate.Body)
                    "the included row is the certificate's own"

                Expect.equal issuance.Subject factId "and names its subject"
            | verdict -> failtestf "expected inclusion, got: %s" (CertificateInclusionVerdict.describe verdict)

            // The same certificate against a deployment that never issued
            // it. This is the probe's own falsifier — an inclusion check
            // that cannot report absence proves nothing about presence.
            let elsewhere = GroundingCertificate.auditTrailLog (TestAuditLog())

            match! GroundingCertificate.checkInclusion elsewhere scopeA certificate with
            | CertificateNotIssued -> ()
            | verdict ->
                failtestf
                    "a foreign certificate must be not-issued, got: %s"
                    (CertificateInclusionVerdict.describe verdict)
        }

        testCaseAsync "offline verification is byte-for-byte unaffected and needs no log at all"
        <| async {
            let secrets = Fakes.TestSecretStore() :> ISecretStore
            let signer = signerOver secrets
            let verifier = DefaultArtefactVerifier.create secrets

            // Two issuers over two identically-seeded stores, one logging
            // and one not, on the same frozen clock.
            let issueWith (audit: IAuditLog) = async {
                let graph, store, gate, events = substrate ()

                let issuer =
                    GroundingCertificate.createIssuerWithClockAudited graph store gate events (Some signer) audit frozen

                let! factId = seed store scopeA "revenue" "h1" 100m
                let! result = issuer.Issue(TestScope.resolved scopeA, "auditor", FactCertificate factId, 5)
                return issued result
            }

            let audit = TestAuditLog()
            let! logged = issueWith ((audit :> IAuditLog))
            let! plain = issueWith (NoOpAuditLog())

            Expect.equal
                (GroundingCertificate.canonicalBytes logged.Body)
                (GroundingCertificate.canonicalBytes plain.Body)
                "the sealed bytes are identical whether or not an issuance log is composed"

            // And the plain path still verifies with nothing but the
            // certificate and a public key — no log reachable, none needed.
            match! GroundingCertificate.verify verifier plain with
            | Ok() -> ()
            | Error e -> failtestf "offline verification must not need the log: %s" (VerificationError.describe e)

            Expect.isEmpty
                (audit.Events
                 |> List.filter (fun e -> AuditEvent.eventTypeName e = "CertificateIssued")
                 |> List.skip 1)
                "the unlogged issuer recorded nothing on the logged issuer's trail"
        }

        testCaseAsync "the enumeration surface lists what was issued, scope-filtered by the audit read path"
        <| async {
            let secrets = Fakes.TestSecretStore() :> ISecretStore
            let signer = signerOver secrets
            let audit = TestAuditLog()
            let graph, store, gate, events = substrate ()

            let issuer =
                GroundingCertificate.createIssuerAudited graph store gate events (Some signer) audit

            let! a1 = seed store scopeA "revenue" "h1" 100m
            let! a2 = seed store scopeA "margin" "h2" 42m
            let! b1 = seed store scopeB "revenue" "h3" 7m

            let! _ = issuer.Issue(TestScope.resolved scopeA, "auditor", FactCertificate a1, 5)
            let! _ = issuer.Issue(TestScope.resolved scopeA, "auditor", FactCertificate a2, 5)
            let! _ = issuer.Issue(TestScope.resolved scopeB, "auditor", FactCertificate b1, 5)

            let log = GroundingCertificate.auditTrailLog audit

            match! GroundingCertificate.listIssued log scopeA with
            | Error reason -> failtestf "enumeration must succeed: %s" reason
            | Ok issuances ->
                Expect.hasLength issuances 2 "both scope-A issuances are enumerable"

                Expect.sequenceEqual
                    (issuances |> List.map _.Subject |> List.sort)
                    (List.sort [ a1; a2 ])
                    "and are the two this scope issued"

                Expect.isFalse
                    (issuances |> List.exists (fun i -> i.Subject = b1))
                    "the other scope's issuance is not visible here (GP 4)"

            match! GroundingCertificate.listIssued log scopeB with
            | Error reason -> failtestf "enumeration must succeed: %s" reason
            | Ok issuances ->
                let only =
                    Expect.wantSome (List.tryExactlyOne issuances) "scope B issued exactly one"

                Expect.equal only.Subject b1 "and it is that scope's own"
        }

        testCaseAsync "a log whose integrity cannot be established refuses to answer, rather than reporting not-issued"
        <| async {
            let secrets = Fakes.TestSecretStore() :> ISecretStore
            let signer = signerOver secrets
            let audit = TestAuditLog()
            let graph, store, gate, events = substrate ()

            let issuer =
                GroundingCertificate.createIssuerAudited graph store gate events (Some signer) audit

            let! factId = seed store scopeA "revenue" "h1" 100m
            let! result = issuer.Issue(TestScope.resolved scopeA, "auditor", FactCertificate factId, 5)
            let certificate = issued result

            // Precondition — the SAME digest against the SAME rows is
            // included when integrity holds. Without this the verdict below
            // could be produced by a log that simply has nothing in it.
            let sound =
                GroundingCertificate.auditTrailLogWithIntegrity audit (fun () -> async { return Ok() })

            match! GroundingCertificate.checkInclusion sound scopeA certificate with
            | CertificateIncluded _ -> ()
            | verdict ->
                failtestf "precondition: expected inclusion, got %s" (CertificateInclusionVerdict.describe verdict)

            let broken =
                GroundingCertificate.auditTrailLogWithIntegrity audit (fun () -> async {
                    return Error "chain broken at record 3"
                })

            match! GroundingCertificate.checkInclusion broken scopeA certificate with
            | IssuanceLogUnverifiable reason ->
                Expect.stringContains reason "record 3" "the verdict carries the ledger's own reason"
            | verdict ->
                failtestf
                    "a broken log must not be reported as evidence about the certificate, got: %s"
                    (CertificateInclusionVerdict.describe verdict)

            // And enumeration refuses on the same terms — an empty list
            // from a broken log would read as "this deployment has issued
            // nothing".
            match! GroundingCertificate.listIssued broken scopeA with
            | Error _ -> ()
            | Ok issuances -> failtestf "enumeration over a broken log must refuse, got %d rows" (List.length issuances)
        }

        testCaseAsync "the attested issue path logs too — the log does not depend on which seal was used"
        <| async {
            let secrets = Fakes.TestSecretStore() :> ISecretStore

            let signer =
                ApplicationSigning.inProcess secrets (NoOpAuditLog() :> IAuditLog) keyId EcdsaP256 "system"
                |> ApplicationSigning.create

            let audit = TestAuditLog()
            let graph, store, gate, events = substrate ()

            let issuer =
                GroundingCertificate.createAttestedIssuerAudited graph store gate events (Some signer) audit

            let! factId = seed store scopeA "revenue" "h1" 100m

            match! issuer.Issue(TestScope.resolved scopeA, "auditor", FactCertificate factId, 5) with
            | Error e -> failtestf "attested issue must succeed: %s" (CertificateError.describe e)
            | Ok certificate ->
                let log = GroundingCertificate.auditTrailLog audit

                match! GroundingCertificate.checkInclusionAttested log scopeA certificate with
                | CertificateIncluded issuance ->
                    Expect.equal
                        issuance.Seal
                        GroundingCertificate.ApplicationSeal
                        "the row records which seal produced it"

                    Expect.equal
                        issuance.Digest
                        (GroundingCertificate.certificateDigest certificate.Body)
                        "over the same canonical body both paths seal, so one log serves both"
                | verdict ->
                    failtestf "the attested issuance must be logged: %s" (CertificateInclusionVerdict.describe verdict)
        }

        testCaseAsync "a refused issuance appends nothing — the log lists only documents that exist"
        <| async {
            let audit = TestAuditLog()
            let graph, store, gate, events = substrate ()

            // No signing substrate composed: issuance refuses (GP 13).
            let issuer =
                GroundingCertificate.createIssuerAudited graph store gate events None audit

            let! factId = seed store scopeA "revenue" "h1" 100m

            match! issuer.Issue(TestScope.resolved scopeA, "auditor", FactCertificate factId, 5) with
            | Ok _ -> failtest "issuance must refuse with no signer"
            | Error SigningUnavailable -> ()
            | Error e -> failtestf "unexpected refusal: %s" (CertificateError.describe e)

            Expect.isEmpty
                (audit.Events
                 |> List.filter (fun e -> AuditEvent.eventTypeName e = "CertificateIssued"))
                "a certificate that was never sealed is not on the issuance log"
        }
    ]