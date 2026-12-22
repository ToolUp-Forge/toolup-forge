// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.AuditSinks.Tests.DeploymentLedgerEvidenceTests

open System
open System.Text
open Expecto
open ToolUp.Platform
open ToolUp.Platform.BlobStorage
open ToolUp.Platform.Compose
open ToolUp.Platform.AuditSinks
open ToolUp.Platform.AuditSinks.ChainedLedger
open ToolUp.Platform.DeploymentVerification
open ToolUp.Platform.Infra
open ToolUp.Platform.Secrets
open ToolUp.Platform.Testing
open ToolUp.ArtefactSigning

// The chained ledger as the deployment verification report and the signing seam
// see it, over real stored bytes: a dropped record is reported at the position
// the chain broke, each head status maps to its own evidence case, and a head
// signed by a composed application signer survives a key rotation.

let private scope = "_platform"

let private ledgerSettings: ChainedLedgerSettings = {
    Container = "audit-ledger"
    PathPrefix = Some "verification"
}

let private newLedgerStorage (dir: TempDir) =
    LocalFileStorage.LocalFileStorage(dir.Path) :> IBlobStorage

/// Append a handful of real audit rows through a real chained sink.
let private seedLedger (storage: IBlobStorage) = async {
    let sink = create "verification-ledger" ledgerSettings storage

    let batch =
        [ 0..4 ]
        |> List.map (fun i ->
            AuditEnvelope.create
                AuditSubject.unattributed
                scope
                (DateTime(2026, 8, 24, 9, 0, 0, DateTimeKind.Utc).AddSeconds(float i))
                (DeploymentVerified {
                    Actor = sprintf "seed-%d" i
                    Outcome = "all-composed-verified"
                    VerdictDigest = sprintf "digest-%d" i
                    Sections = []
                    ExitCode = 0
                    OccurredAt = DateTimeOffset(DateTime(2026, 8, 24, 9, 0, 0, DateTimeKind.Utc))
                }))

    match! sink.Deliver batch with
    | Ok() -> return ()
    | Error message -> return failwithf "ledger seed failed: %s" message
}

let private segmentName (storage: IBlobStorage) = async {
    let! names = storage.List(ledgerSettings.Container, "verification/records/")

    return
        names
        |> List.sortWith (fun a b -> String.CompareOrdinal(a, b))
        |> List.exactlyOne
}

/// Drop one record from the middle of the stored segment — the byte-level
/// perturbation the Phase 658 pack uses, so the ledger section is
/// answered by what survives rather than by an in-memory copy.
let private dropMiddleRecord (storage: IBlobStorage) = async {
    let! name = segmentName storage

    match! storage.Download(ledgerSettings.Container, name) with
    | Error message -> return failwithf "segment read failed: %s" message
    | Ok bytes ->
        let lines =
            Encoding.UTF8.GetString bytes
            |> fun text -> text.Split '\n'
            |> Array.filter (String.IsNullOrWhiteSpace >> not)
            |> Array.toList

        let survivors =
            lines
            |> List.mapi (fun i l -> i, l)
            |> List.filter (fun (i, _) -> i <> 2)
            |> List.map snd

        match! storage.Upload(ledgerSettings.Container, name, Encoding.UTF8.GetBytes(String.Join("\n", survivors))) with
        | Ok _ -> return ()
        | Error message -> return failwithf "segment write failed: %s" message
}

let private rowAt (offset: float) =
    AuditEnvelope.create
        AuditSubject.unattributed
        scope
        (DateTime(2026, 8, 22, 9, 0, 0, DateTimeKind.Utc).AddSeconds offset)
        (UserLoggedIn {
            UserId = UserId(sprintf "user-%d" (int offset))
            AuthProvider = "Header"
        })

let tests =
    testList "Phase 686 — deployment verification report" [
        test "audit ledger — a real dropped record, positioned" {
            use dir = TempDir.create "deployment-verification"
            let storage = newLedgerStorage dir
            seedLedger storage |> Async.RunSynchronously
            dropMiddleRecord storage |> Async.RunSynchronously

            match
                deploymentVerificationSource ledgerSettings storage None ()
                |> Async.RunSynchronously
            with
            | Ok(LedgerChainBroken(position, _, _)) ->
                Expect.isGreaterThan position 0L "the evidence names the position the chain broke at"
            | other -> failtestf "expected LedgerChainBroken, got %A" other
        }

        testList "the ledger mapper" [
            test "an unverifiable head and an invalid one map to different cases" {
                let unverifiable =
                    toLedgerIntegrity (
                        LedgerHeadUntrusted(3L, "head", HeadSignatureUnverifiable("Ed25519", "no verifier supplied"))
                    )

                let invalid =
                    toLedgerIntegrity (LedgerHeadUntrusted(3L, "head", HeadSignatureInvalid("key-1", "Ed25519")))

                match unverifiable, invalid with
                | LedgerHeadUnverifiable _, LedgerHeadRejected _ -> ()
                | u, i -> failtestf "expected Unverifiable / Rejected, got %A / %A" u i
            }

            test "a clean verified head maps through with its record count" {
                match toLedgerIntegrity (LedgerVerified(11L, "head", HeadUnsigned)) with
                | LedgerChainVerified(records, digest, signature) ->
                    Expect.equal records 11L "the record count survives"
                    Expect.equal digest "head" "the head digest survives"
                    Expect.stringContains signature "unsigned" "an unsigned head says so rather than reading as valid"
                | other -> failtestf "expected LedgerChainVerified, got %A" other
            }
        ]

        testCaseAsync "a head signed by a composed application signer verifies after a key rotation"
        <| async {
            use dir = TempDir.create "ledger-head-signing"
            let storage = newLedgerStorage dir
            let secrets = Fakes.TestSecretStore() :> ISecretStore

            let signerUnder keyId =
                ApplicationSigning.inProcess secrets (NoOpAuditLog() :> IAuditLog) keyId EcdsaP256 "system"
                |> ApplicationSigning.create

            let sinkUnder signer =
                ApplicationKeyedSigning.signer "audit.ledger.head" signer
                |> LedgerHeadSigning.ofKeyedSigner
                |> createSigned "ledger" ledgerSettings storage

            let oldSigner = signerUnder "deployment-key-v1"
            let newSigner = signerUnder "deployment-key-v2"

            let verifier =
                ApplicationKeyedSigning.verifier "audit.ledger.head" newSigner
                |> LedgerHeadSigning.verifierOfKeyed

            let expectHead count key = async {
                match! verify ledgerSettings storage (Some verifier) with
                | Ok(LedgerVerified(records, _, HeadSignatureValid(keyId, algorithm))) ->
                    Expect.equal records count "every delivered row is in the chain"
                    Expect.equal keyId key "the head names the key that signed it"

                    Expect.equal
                        algorithm
                        (ApplicationKeyedSigning.scheme Attribution)
                        "and the scheme names the level the signature claims"
                | other -> failtestf "the signed head must verify; got %A" other
            }

            let! first = (sinkUnder oldSigner).Deliver [ rowAt 0.0; rowAt 1.0 ]
            Expect.isOk first "the first batch is accepted"
            do! expectHead 2L "deployment-key-v1"

            let! second = (sinkUnder newSigner).Deliver [ rowAt 2.0 ]
            Expect.isOk second "the chain continues across the rotation"
            do! expectHead 3L "deployment-key-v2"
        }
    ]