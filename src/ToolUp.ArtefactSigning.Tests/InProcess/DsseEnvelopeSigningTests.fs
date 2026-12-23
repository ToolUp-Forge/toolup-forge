// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.ArtefactSigning.Tests.InProcess.DsseEnvelopeSigningTests

open System
open System.Security.Cryptography
open Expecto
open ToolUp.Platform
open ToolUp.Platform.Secrets
open ToolUp.Platform.Audit
open ToolUp.Platform.Testing
open ToolUp.ArtefactSigning
open ToolUp.ArtefactSigning.Tests.Support.InMemoryStores

// ─── The DSSE verifier reads its key as a PUBLIC key only ───────────────
//
// The verifying key is read by the same parser the detached-JWS anchors
// use, so a private key, an unsupported key or malformed text is refused
// with a verdict that repeats none of the offered text.

let private subject = {
    Name = "artefact"
    Digest = [ "sha256", String('a', 64) ]
}

let private predicateType = "https://example.test/predicate/v1"

let private expectation = {
    PredicateType = predicateType
    SubjectDigest = None
}

let private signWith (signer: IStatementEnvelopeSigner) : DsseEnvelope =
    match
        DsseEnvelope.sign signer [ subject ] predicateType "{}"
        |> Async.RunSynchronously
    with
    | Ok e -> e
    | Error e -> failtestf "signing must succeed; got %s" e

/// A P-256 signer holding its own key, under any key id (the empty one included).
let private p256Signer (keyId: string) (ec: ECDsa) : IStatementEnvelopeSigner =
    { new IStatementEnvelopeSigner with
        member _.KeyId() = keyId

        member _.SignPreAuthenticated(pae: byte[]) = async {
            let signature =
                ec.SignData(pae, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence)

            return Ok { KeyId = keyId; Signature = signature }
        }
    }

let private meta keyId algorithm pem : PublicKeyMetadata = {
    KeyId = keyId
    Algorithm = algorithm
    Pem = pem
    Jwk = ""
}

let private storeSigned algorithm =
    let secrets = TestSecretStore() :> ISecretStore

    let envelope = signWith (DsseEnvelopeSigning.fromSecretStore secrets "k1" algorithm)

    let key =
        (DefaultArtefactSigner.createSystem secrets (InMemoryAuditLog()) "k1" algorithm).VerifyKey()
        |> Async.RunSynchronously

    envelope, key

let private malformed (verdict: EnvelopeVerdict) =
    match verdict with
    | EnvelopeMalformed reason -> reason
    | v -> failtestf "expected EnvelopeMalformed, got %s" (EnvelopeVerdict.describe v)

let private pemOf label (der: byte[]) = PemEncoding.WriteString(label, der)

let tests =
    testList "DSSE envelope signing: verifying key" [
        for algorithm in [ EcdsaP256; Ed25519 ] do
            test $"a public PEM verifies ({algorithm})" {
                let envelope, key = storeSigned algorithm
                Expect.equal (DsseEnvelopeSigning.verifySignature key envelope) EnvelopeValid "valid"
            }

        test "an empty key id keeps verifying" {
            use ec = ECDsa.Create(ECCurve.NamedCurves.nistP256)
            let envelope = signWith (p256Signer "" ec)

            Expect.equal
                (DsseEnvelopeSigning.verifySignature (meta "" EcdsaP256 (ec.ExportSubjectPublicKeyInfoPem())) envelope)
                EnvelopeValid
                "valid"
        }

        test "a tampered signature still fails" {
            let envelope, key = storeSigned EcdsaP256
            let other, _ = storeSigned EcdsaP256

            Expect.equal
                (DsseEnvelopeSigning.verifySignature key other)
                EnvelopeSignatureInvalid
                "a signature by another key"
        }

        test "private key PEMs are refused, whatever their form, with no key text in the verdict" {
            use ec = ECDsa.Create(ECCurve.NamedCurves.nistP256)
            let envelope = signWith (p256Signer "k1" ec)

            let ed25519Pkcs8 =
                Array.append
                    [|
                        0x30uy
                        0x2euy
                        0x02uy
                        0x01uy
                        0x00uy
                        0x30uy
                        0x05uy
                        0x06uy
                        0x03uy
                        0x2buy
                        0x65uy
                        0x70uy
                        0x04uy
                        0x22uy
                        0x04uy
                        0x20uy
                    |]
                    (RandomNumberGenerator.GetBytes 32)

            let cases = [
                "P-256 PKCS#8", EcdsaP256, ec.ExportPkcs8PrivateKeyPem()
                "P-256 SEC 1", EcdsaP256, ec.ExportECPrivateKeyPem()
                "Ed25519 PKCS#8", Ed25519, pemOf "PRIVATE KEY" ed25519Pkcs8
            ]

            for name, algorithm, pem in cases do
                let verdict = DsseEnvelopeSigning.verifySignature (meta "k1" algorithm pem) envelope
                let reason = malformed verdict

                let body =
                    pem.Split('\n')
                    |> Array.filter (fun (l: string) ->
                        l.Length > 8 && not (l.StartsWith("-----", StringComparison.Ordinal)))

                for line in body do
                    Expect.isFalse (reason.Contains(line.Trim())) $"{name}: no key material in the reason"
        }

        test "an unsupported or malformed key is unreadable, never a failed signature" {
            let envelope, _ = storeSigned EcdsaP256
            use rsa = RSA.Create(2048)

            for pem in [ rsa.ExportSubjectPublicKeyInfoPem(); "not a pem"; "" ] do
                malformed (DsseEnvelopeSigning.verifySignature (meta "k1" EcdsaP256 pem) envelope)
                |> ignore
        }
    ]