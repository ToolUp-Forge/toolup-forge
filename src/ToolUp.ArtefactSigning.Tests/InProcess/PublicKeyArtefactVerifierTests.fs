// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.ArtefactSigning.Tests.InProcess.PublicKeyArtefactVerifierTests

open System
open System.Security.Cryptography
open System.Text
open System.Text.Json.Nodes
open System.Text.RegularExpressions
open Expecto
open ToolUp.Platform
open ToolUp.Platform.Secrets
open ToolUp.Platform.Testing
open ToolUp.ArtefactSigning
open ToolUp.ArtefactSigning.Tests.Support.InMemoryStores
open ToolUp.ArtefactSigning.Tests.Contracts

// ─── A relying party verifies against a registered public key ───────────
//
// Every signature below is made by a party whose key store the verifier
// never sees: the verifier holds that party's PUBLIC key, as PEM or JWK,
// and nothing else.

let private artefact = Encoding.UTF8.GetBytes "a peer's signed event"

/// A signing party with its own store, as another deployment would be.
type private Party = {
    Signer: IArtefactSigner
    Store: ISecretStore
}

let private party (keyId: string) (algorithm: SigningAlgorithm) : Party =
    let store = TestSecretStore() :> ISecretStore

    {
        Signer = DefaultArtefactSigner.createSystem store (InMemoryAuditLog()) keyId algorithm
        Store = store
    }

let private sign (p: Party) (bytes: byte[]) : ArtefactSignature =
    match p.Signer.Sign bytes |> Async.RunSynchronously with
    | Ok signature -> signature
    | Error e -> failtestf "signing must succeed; got %s" (SigningError.describe e)

let private publicKey (p: Party) : PublicKeyMetadata =
    p.Signer.VerifyKey() |> Async.RunSynchronously

let private anchorOk (result: Result<PublicKeyAnchor, PublicKeyAnchorError>) : PublicKeyAnchor =
    match result with
    | Ok anchor -> anchor
    | Error e -> failtestf "the anchor must build; got %s" (PublicKeyAnchorError.describe e)

let private pemAnchor (p: Party) : PublicKeyAnchor =
    let key = publicKey p
    PublicKeyAnchor.ofPem key.KeyId key.Pem |> anchorOk

let private verify (verifier: IArtefactVerifier) (bytes: byte[]) (signature: ArtefactSignature) =
    verifier.Verify(bytes, signature) |> Async.RunSynchronously

let private expectRefused (expected: VerificationError) (actual: Result<unit, VerificationError>) (because: string) =
    match actual with
    | Ok() -> failtestf "%s: the signature was ACCEPTED" because
    | Error e -> Expect.equal e expected because

let private expectRefusedHow
    (pred: VerificationError -> bool)
    (actual: Result<unit, VerificationError>)
    (because: string)
    =
    match actual with
    | Ok() -> failtestf "%s: the signature was ACCEPTED" because
    | Error e -> Expect.isTrue (pred e) $"{because}: got {VerificationError.describe e}"

let private anchorError (result: Result<PublicKeyAnchor, PublicKeyAnchorError>) : PublicKeyAnchorError =
    match result with
    | Ok anchor -> failtestf "the input must be refused; it built anchor '%s'" anchor.KeyId
    | Error e -> e

// ── a hand-built JWS, so a header the signer would never write can still
//    carry a signature that is cryptographically VALID ────────────────────

let private b64u (bytes: byte[]) = JwsBuilder.base64UrlEncode bytes

/// Sign `bytes` with `ec` under exactly `headerJson`. The signature is
/// genuine: only the header's claims are what a test varies.
let private handSigned (ec: ECDsa) (recordKeyId: string) (headerJson: string) (bytes: byte[]) : ArtefactSignature =
    let encodedHeader = b64u (Encoding.UTF8.GetBytes headerJson)
    let input = JwsBuilder.signingInput encodedHeader bytes

    let signature =
        ec.SignData(input, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation)

    {
        KeyId = recordKeyId
        Algorithm = EcdsaP256
        SignedAt = DateTimeOffset.UtcNow
        DetachedJws = JwsBuilder.assembleDetachedJws encodedHeader signature
    }

let private handKey () =
    let ec = ECDsa.Create(ECCurve.NamedCurves.nistP256)
    ec, ec.ExportSubjectPublicKeyInfoPem()

/// Replace the header of an existing signature, keeping its signature bytes.
let private withHeader (mutate: JsonObject -> unit) (signature: ArtefactSignature) : ArtefactSignature =
    let parts = signature.DetachedJws.Split('.')

    let header =
        JsonNode.Parse(Encoding.UTF8.GetString(JwsBuilder.base64UrlDecode parts[0])).AsObject()

    mutate header
    let encoded = b64u (Encoding.UTF8.GetBytes(header.ToJsonString()))

    {
        signature with
            DetachedJws = encoded + ".." + parts[2]
    }

/// Replace the header of an existing signature with exactly `headerJson`,
/// which may say what a JSON object cannot hold (a member named twice).
let private withRawHeader (headerJson: string) (signature: ArtefactSignature) : ArtefactSignature =
    let parts = signature.DetachedJws.Split('.')

    {
        signature with
            DetachedJws = b64u (Encoding.UTF8.GetBytes headerJson) + ".." + parts[2]
    }

let private isMalformedSignature =
    function
    | MalformedSignature _ -> true
    | _ -> false

let private sha256Hex (bytes: byte[]) =
    "sha256:" + Convert.ToHexString(SHA256.HashData bytes).ToLowerInvariant()

let private pemBody (pem: string) =
    pem.Split('\n')
    |> Array.filter (fun l -> not (l.StartsWith "-----"))
    |> String.concat ""
    |> fun s -> s.Trim()

let private verifierOf (results: (unit -> Result<unit, VerificationError>) list) =
    results
    |> List.map (fun answer ->
        { new IArtefactVerifier with
            member _.Verify(_, _) = async { return answer () }
        })

let private signAsync (p: Party) (bytes: byte[]) = async { return sign p bytes }

// ── hostile text: every entry is refused as data by BOTH constructors ───

let private pemOfDer (der: byte[]) =
    "-----BEGIN PUBLIC KEY-----\n"
    + Convert.ToBase64String der
    + "\n-----END PUBLIC KEY-----\n"

/// `depth` SEQUENCEs, each wrapping the next, around a NULL.
let private nestedDer (depth: int) : byte[] =
    let length (n: int) =
        if n < 0x80 then [| byte n |]
        elif n < 0x100 then [| 0x81uy; byte n |]
        elif n < 0x10000 then [| 0x82uy; byte (n >>> 8); byte n |]
        else [| 0x83uy; byte (n >>> 16); byte (n >>> 8); byte n |]

    let mutable inner = [| 0x05uy; 0x00uy |]

    for _ in 1..depth do
        inner <- Array.concat [ [| 0x30uy |]; length inner.Length; inner ]

    inner

/// A P-256 SubjectPublicKeyInfo around any `point` bytes, valid or not.
let private p256SpkiOf (point: byte[]) : byte[] =
    let algorithm = Convert.FromHexString "301306072a8648ce3d020106082a8648ce3d030107"

    let bitString =
        Array.concat [ [| 0x03uy; byte (point.Length + 1); 0x00uy |]; point ]

    let body = Array.append algorithm bitString
    Array.concat [ [| 0x30uy; byte body.Length |]; body ]

let private hostileTexts () : (string * string) list =
    let x =
        let jwk = JsonNode.Parse((publicKey (party "peer-key-v1" Ed25519)).Jwk)
        jwk["x"].GetValue<string>()

    let okp = "\"kty\":\"OKP\",\"crv\":\"Ed25519\",\"x\":\"" + x + "\""
    let escape = "\\u"
    let lone = string (char 0xD800)
    let mib = 8 * 1024 * 1024

    [
        "a member named twice", "{" + okp + ",\"x\":\"" + x + "\"}"
        "a private member named twice", "{\"kty\":\"OKP\",\"d\":\"a\",\"d\":\"b\"}"
        "kty named twice", "{\"kty\":\"EC\"," + okp + "}"
        "a member named twice, once escaped", "{" + okp + ",\"" + escape + "0078\":\"" + x + "\"}"
        "a duplicate nested in an unread member", "{" + okp + ",\"ext\":{\"a\":1,\"a\":2}}"
        "a duplicate nested in an array", "{" + okp + ",\"ext\":[{\"a\":1,\"a\":2}]}"
        "a lone surrogate escape in x", "{\"kty\":\"OKP\",\"crv\":\"Ed25519\",\"x\":\"" + escape + "D800\"}"
        "a lone surrogate escape in kty", "{\"kty\":\"" + escape + "D800\"}"
        "a lone surrogate escape in kid", "{" + okp + ",\"kid\":\"" + escape + "D800\"}"
        "a lone surrogate escape in a member name", "{" + okp + ",\"" + escape + "D800\":1}"
        "a raw lone surrogate", "{\"kty\":\"" + lone + "\"}"
        "a raw lone surrogate in a PEM body", "-----BEGIN PUBLIC KEY-----\n" + lone + "\n-----END PUBLIC KEY-----\n"
        "a NUL in a member", "{\"kty\":\"OKP" + string (char 0) + "\"}"
        "a number out of range", "{\"kty\":1e400}"
        "JSON nested 100,000 deep", String.replicate 100000 "[" + String.replicate 100000 "]"
        "objects nested 100,000 deep", String.replicate 100000 "{\"a\":" + "1" + String.replicate 100000 "}"
        "an 8 MiB member", "{\"kty\":\"OKP\",\"crv\":\"Ed25519\",\"x\":\"" + String('A', mib) + "\"}"
        "an 8 MiB PEM body", pemOfDer (Array.zeroCreate mib)
        "DER nested 10,000 deep", pemOfDer (nestedDer 10000)
        "an indefinite-length encoding", pemOfDer [| 0x30uy; 0x80uy; 0x05uy; 0x00uy; 0x00uy; 0x00uy |]
        "the point at infinity", pemOfDer (p256SpkiOf [| 0x00uy |])
        "a P-256 point off the curve", pemOfDer (p256SpkiOf (Array.append [| 0x04uy |] (Array.zeroCreate 64)))
        "null", null
        "the empty string", ""
        "JSON null", "null"
        "a JSON array", "[]"
        "a JSON string", "\"key\""
        "an empty object", "{}"
    ]

/// The seam's contract, bound to the own-store verifier, the anchor
/// verifier under both algorithms, and their composition.
let private contractBindings =
    testList "the IArtefactVerifier contract" [
        IArtefactVerifierContract.tests "own store (DefaultArtefactVerifier)" (fun () ->
            let own = party "own-key" EcdsaP256

            {
                Verifier = DefaultArtefactVerifier.create own.Store
                SignHeld = signAsync own
                SignUnheld = signAsync (party "stranger-key" EcdsaP256)
            })

        for algorithm in [ EcdsaP256; Ed25519 ] do
            IArtefactVerifierContract.tests $"anchors ({SigningAlgorithm.jwsAlg algorithm})" (fun () ->
                let peer = party "peer-key-v1" algorithm

                {
                    Verifier = PublicKeyArtefactVerifier.create [ pemAnchor peer ]
                    SignHeld = signAsync peer
                    SignUnheld = signAsync (party "stranger-key" algorithm)
                })

        IArtefactVerifierContract.tests "own store then anchors (firstOf)" (fun () ->
            let own = party "own-key" EcdsaP256
            let peer = party "peer-key-v1" Ed25519

            {
                Verifier =
                    ArtefactVerifier.firstOf [
                        DefaultArtefactVerifier.create own.Store
                        PublicKeyArtefactVerifier.create [ pemAnchor peer ]
                    ]
                SignHeld = signAsync peer
                SignUnheld = signAsync (party "stranger-key" EcdsaP256)
            })
    ]

[<Tests>]
let tests =
    testList "Public-key artefact verifier" [
        contractBindings

        testList "a peer's signature verifies against its anchor" [
            for algorithm in [ EcdsaP256; Ed25519 ] do
                testCase $"from PEM ({SigningAlgorithm.jwsAlg algorithm})"
                <| fun () ->
                    let peer = party "peer-key-v1" algorithm
                    let verifier = PublicKeyArtefactVerifier.create [ pemAnchor peer ]

                    Expect.equal
                        (verify verifier artefact (sign peer artefact))
                        (Ok())
                        "a peer-signed artefact verifies"

                testCase $"from JWK ({SigningAlgorithm.jwsAlg algorithm})"
                <| fun () ->
                    let peer = party "peer-key-v1" algorithm
                    let key = publicKey peer
                    let anchor = PublicKeyAnchor.ofJwk key.KeyId key.Jwk |> anchorOk
                    Expect.equal anchor.Algorithm algorithm "the key decides the anchor's algorithm"
                    let verifier = PublicKeyArtefactVerifier.create [ anchor ]

                    Expect.equal
                        (verify verifier artefact (sign peer artefact))
                        (Ok())
                        "a peer-signed artefact verifies"
        ]

        testList "a signature that is not the peer's is refused" [
            testCase "a tampered artefact"
            <| fun () ->
                let peer = party "peer-key-v1" EcdsaP256
                let verifier = PublicKeyArtefactVerifier.create [ pemAnchor peer ]
                let tampered = Encoding.UTF8.GetBytes "a peer's signed event, edited"
                expectRefused Tampered (verify verifier tampered (sign peer artefact)) "tampered bytes are refused"

            testCase "a signature under another key that borrows the anchored key id"
            <| fun () ->
                let peer = party "peer-key-v1" EcdsaP256
                let impostor = party "peer-key-v1" EcdsaP256
                let verifier = PublicKeyArtefactVerifier.create [ pemAnchor peer ]

                expectRefused
                    Tampered
                    (verify verifier artefact (sign impostor artefact))
                    "the key id is a label; the anchored key is what verifies"

            testCase "an unknown key id is UnknownKey, never another anchor"
            <| fun () ->
                let peer = party "peer-key-v1" EcdsaP256
                let stranger = party "stranger-key" EcdsaP256
                let verifier = PublicKeyArtefactVerifier.create [ pemAnchor peer ]

                expectRefused
                    (UnknownKey "stranger-key")
                    (verify verifier artefact (sign stranger artefact))
                    "no anchor carries the key id"

            testCase "an empty anchor set knows no key"
            <| fun () ->
                let peer = party "peer-key-v1" EcdsaP256
                let verifier = PublicKeyArtefactVerifier.create []
                expectRefused (UnknownKey "peer-key-v1") (verify verifier artefact (sign peer artefact)) "no anchors"
        ]

        testList "the anchor pins the algorithm and the key id, not the header" [
            testCase "a header swapped to another algorithm is refused before any crypto"
            <| fun () ->
                let peer = party "peer-key-v1" EcdsaP256
                let verifier = PublicKeyArtefactVerifier.create [ pemAnchor peer ]

                let swapped =
                    sign peer artefact |> withHeader (fun h -> h["alg"] <- JsonValue.Create "EdDSA")

                expectRefused
                    (UnsupportedAlgorithm "EdDSA")
                    (verify verifier artefact swapped)
                    "alg is pinned per anchor"

            testCase "a header naming alg none is refused"
            <| fun () ->
                let peer = party "peer-key-v1" Ed25519
                let verifier = PublicKeyArtefactVerifier.create [ pemAnchor peer ]

                let none =
                    sign peer artefact |> withHeader (fun h -> h["alg"] <- JsonValue.Create "none")

                expectRefused (UnsupportedAlgorithm "none") (verify verifier artefact none) "alg none is never accepted"

            testCase "a VALID signature whose header spells the algorithm other than ES256 is refused"
            <| fun () ->
                let ec, pem = handKey ()
                use ec = ec

                let verifier =
                    PublicKeyArtefactVerifier.create [ PublicKeyAnchor.ofPem "hand" pem |> anchorOk ]

                let signature =
                    handSigned ec "hand" """{"alg":"EcdsaP256","kid":"hand","typ":"JOSE"}""" artefact

                expectRefused
                    (UnsupportedAlgorithm "EcdsaP256")
                    (verify verifier artefact signature)
                    "only the anchor's JWS alg name is admitted"

            testCase "a signature record naming another algorithm than the anchor is refused"
            <| fun () ->
                let peer = party "peer-key-v1" EcdsaP256
                let verifier = PublicKeyArtefactVerifier.create [ pemAnchor peer ]

                let relabelled = {
                    sign peer artefact with
                        Algorithm = Ed25519
                }

                expectRefused
                    (UnsupportedAlgorithm "EdDSA")
                    (verify verifier artefact relabelled)
                    "the record cannot choose"

            testCase "a VALID signature whose header names another key id than the record is refused"
            <| fun () ->
                let ec, pem = handKey ()
                use ec = ec

                let verifier =
                    PublicKeyArtefactVerifier.create [ PublicKeyAnchor.ofPem "hand" pem |> anchorOk ]

                let signature =
                    handSigned ec "hand" """{"alg":"ES256","kid":"someone-else","typ":"JOSE"}""" artefact

                expectRefusedHow
                    (function
                    | MalformedSignature _ -> true
                    | _ -> false)
                    (verify verifier artefact signature)
                    "header and record must name one key"

            testCase "a VALID signature whose header names no key id is refused"
            <| fun () ->
                let ec, pem = handKey ()
                use ec = ec

                let verifier =
                    PublicKeyArtefactVerifier.create [ PublicKeyAnchor.ofPem "hand" pem |> anchorOk ]

                let signature = handSigned ec "hand" """{"alg":"ES256","typ":"JOSE"}""" artefact

                expectRefusedHow
                    (function
                    | MalformedSignature _ -> true
                    | _ -> false)
                    (verify verifier artefact signature)
                    "a header must name its key"

            testCase "a VALID signature whose header declares crit is refused"
            <| fun () ->
                let ec, pem = handKey ()
                use ec = ec

                let verifier =
                    PublicKeyArtefactVerifier.create [ PublicKeyAnchor.ofPem "hand" pem |> anchorOk ]

                let signature =
                    handSigned ec "hand" """{"alg":"ES256","kid":"hand","crit":["b64"],"b64":false}""" artefact

                expectRefusedHow
                    (function
                    | MalformedSignature _ -> true
                    | _ -> false)
                    (verify verifier artefact signature)
                    "a critical extension this verifier does not honour"

            for name, header in
                [
                    "alg", """{"alg":"ES256","alg":"ES256","kid":"hand"}"""
                    "alg with two values", """{"alg":"EdDSA","alg":"ES256","kid":"hand"}"""
                    "kid", """{"alg":"ES256","kid":"hand","kid":"hand"}"""
                ] do
                testCase $"a VALID signature whose header names {name} twice is refused, not thrown"
                <| fun () ->
                    let ec, pem = handKey ()
                    use ec = ec

                    let verifier =
                        PublicKeyArtefactVerifier.create [ PublicKeyAnchor.ofPem "hand" pem |> anchorOk ]

                    expectRefusedHow
                        isMalformedSignature
                        (verify verifier artefact (handSigned ec "hand" header artefact))
                        "a header member named twice picks no winner"

            testCase "the own-store verifier refuses a header naming alg twice, not thrown"
            <| fun () ->
                let own = party "own-key" EcdsaP256

                let doubled =
                    sign own artefact
                    |> withRawHeader """{"alg":"ES256","alg":"ES256","kid":"own-key"}"""

                expectRefusedHow
                    isMalformedSignature
                    (verify (DefaultArtefactVerifier.create own.Store) artefact doubled)
                    "the shared JWS decoder refuses it before any key is read"

            testCase "the control: the same hand-built signature with an honest header verifies"
            <| fun () ->
                let ec, pem = handKey ()
                use ec = ec

                let verifier =
                    PublicKeyArtefactVerifier.create [ PublicKeyAnchor.ofPem "hand" pem |> anchorOk ]

                let signature =
                    handSigned ec "hand" """{"alg":"ES256","kid":"hand","typ":"JOSE"}""" artefact

                Expect.equal (verify verifier artefact signature) (Ok()) "the hand-built route is sound"
        ]

        testList "the fingerprint names the key, however it arrived" [
            for algorithm in [ EcdsaP256; Ed25519 ] do
                testCase $"PEM, JWK, CRLF and re-wrapped PEM agree ({SigningAlgorithm.jwsAlg algorithm})"
                <| fun () ->
                    let key = publicKey (party "peer-key-v1" algorithm)

                    let fromPem =
                        PublicKeyAnchor.ofPem key.KeyId key.Pem
                        |> anchorOk
                        |> PublicKeyAnchor.fingerprint

                    let fromJwk =
                        PublicKeyAnchor.ofJwk key.KeyId key.Jwk
                        |> anchorOk
                        |> PublicKeyAnchor.fingerprint

                    let crlf =
                        PublicKeyAnchor.ofPem key.KeyId (key.Pem.Replace("\n", "\r\n"))
                        |> anchorOk
                        |> PublicKeyAnchor.fingerprint

                    let body = pemBody key.Pem

                    let rewrapped =
                        $"some preamble\n-----BEGIN PUBLIC KEY-----\n  {body.Substring(0, 10)}\n\t{body.Substring 10}  \n-----END PUBLIC KEY-----\n"
                        |> PublicKeyAnchor.ofPem key.KeyId
                        |> anchorOk
                        |> PublicKeyAnchor.fingerprint

                    Expect.isTrue (Regex.IsMatch(fromPem, "^sha256:[0-9a-f]{64}$")) $"the shape: {fromPem}"
                    Expect.equal fromPem (sha256Hex (Convert.FromBase64String body)) "SHA-256 over the SPKI DER"
                    Expect.equal fromJwk fromPem "a JWK of the key"
                    Expect.equal crlf fromPem "CRLF line endings"
                    Expect.equal rewrapped fromPem "other wrapping and whitespace"

            testCase "the key id is not part of the fingerprint; another key is"
            <| fun () ->
                let key = publicKey (party "peer-key-v1" EcdsaP256)
                let other = publicKey (party "peer-key-v1" EcdsaP256)

                let fp keyId pem =
                    PublicKeyAnchor.ofPem keyId pem |> anchorOk |> PublicKeyAnchor.fingerprint

                Expect.equal (fp "label-a" key.Pem) (fp "label-b" key.Pem) "one key, two labels, one fingerprint"
                Expect.notEqual (fp "peer-key-v1" key.Pem) (fp "peer-key-v1" other.Pem) "two keys, two fingerprints"
        ]

        testList "an anchor refuses what it cannot hold, at construction" [
            testCase "a PKCS#8 private key PEM, without echoing it"
            <| fun () ->
                use ec = ECDsa.Create(ECCurve.NamedCurves.nistP256)
                let pem = ec.ExportPkcs8PrivateKeyPem()
                let e = anchorError (PublicKeyAnchor.ofPem "k" pem)
                Expect.equal e PrivateKeyMaterial "a private key is refused"
                let said = PublicKeyAnchorError.describe e
                Expect.isFalse (said.Contains((pemBody pem).Substring(0, 20))) "the error repeats none of the key"

            testCase "a SEC 1 EC private key PEM"
            <| fun () ->
                use ec = ECDsa.Create(ECCurve.NamedCurves.nistP256)

                Expect.equal
                    (anchorError (PublicKeyAnchor.ofPem "k" (ec.ExportECPrivateKeyPem())))
                    PrivateKeyMaterial
                    "refused"

            testCase "a private key smuggled under a PUBLIC KEY label"
            <| fun () ->
                use ec = ECDsa.Create(ECCurve.NamedCurves.nistP256)
                let der = Convert.ToBase64String(ec.ExportPkcs8PrivateKey())
                let pem = $"-----BEGIN PUBLIC KEY-----\n{der}\n-----END PUBLIC KEY-----\n"

                Expect.equal
                    (anchorError (PublicKeyAnchor.ofPem "k" pem))
                    PrivateKeyMaterial
                    "the DER is read, not the label"

            testCase "a public key followed by a private key block"
            <| fun () ->
                use ec = ECDsa.Create(ECCurve.NamedCurves.nistP256)
                let both = ec.ExportSubjectPublicKeyInfoPem() + "\n" + ec.ExportPkcs8PrivateKeyPem()
                Expect.equal (anchorError (PublicKeyAnchor.ofPem "k" both)) PrivateKeyMaterial "refused whole"

            for algorithm in [ EcdsaP256; Ed25519 ] do
                testCase $"a private JWK, without echoing d ({SigningAlgorithm.jwsAlg algorithm})"
                <| fun () ->
                    let key = publicKey (party "peer-key-v1" algorithm)
                    let jwk = JsonNode.Parse(key.Jwk).AsObject()
                    let secret = "c2VjcmV0LXNjYWxhci1ub3QtdG8tYmUtZWNob2Vk"
                    jwk["d"] <- JsonValue.Create secret
                    let e = anchorError (PublicKeyAnchor.ofJwk key.KeyId (jwk.ToJsonString()))
                    Expect.equal e PrivateKeyMaterial "a JWK carrying d is refused"
                    Expect.isFalse ((PublicKeyAnchorError.describe e).Contains secret) "d is never repeated"

            testCase "a P-384 key, from PEM and JWK"
            <| fun () ->
                use ec = ECDsa.Create(ECCurve.NamedCurves.nistP384)

                Expect.isTrue
                    (match anchorError (PublicKeyAnchor.ofPem "k" (ec.ExportSubjectPublicKeyInfoPem())) with
                     | UnsupportedKey _ -> true
                     | _ -> false)
                    "a curve this package does not sign with"

                let p = ec.ExportParameters false

                let jwk = $"""{{"kty":"EC","crv":"P-384","x":"{b64u p.Q.X}","y":"{b64u p.Q.Y}"}}"""

                Expect.isTrue
                    (match anchorError (PublicKeyAnchor.ofJwk "k" jwk) with
                     | UnsupportedKey _ -> true
                     | _ -> false)
                    "the same from a JWK"

            testCase "an RSA key, from PEM and JWK"
            <| fun () ->
                use rsa = RSA.Create 2048

                Expect.isTrue
                    (match anchorError (PublicKeyAnchor.ofPem "k" (rsa.ExportSubjectPublicKeyInfoPem())) with
                     | UnsupportedKey _ -> true
                     | _ -> false)
                    "RSA is not signed with here"

                Expect.isTrue
                    (match anchorError (PublicKeyAnchor.ofJwk "k" """{"kty":"RSA","n":"AQAB","e":"AQAB"}""") with
                     | UnsupportedKey _ -> true
                     | _ -> false)
                    "nor from a JWK"

            testCase "a JWK whose alg contradicts its key"
            <| fun () ->
                let key = publicKey (party "peer-key-v1" EcdsaP256)
                let jwk = JsonNode.Parse(key.Jwk).AsObject()
                jwk["alg"] <- JsonValue.Create "EdDSA"

                Expect.isTrue
                    (match anchorError (PublicKeyAnchor.ofJwk key.KeyId (jwk.ToJsonString())) with
                     | UnsupportedKey _ -> true
                     | _ -> false)
                    "the key, not the JWK's alg, decides; a contradiction is refused"

            testCase "a JWK declared for encryption"
            <| fun () ->
                let key = publicKey (party "peer-key-v1" EcdsaP256)
                let jwk = JsonNode.Parse(key.Jwk).AsObject()
                jwk["use"] <- JsonValue.Create "enc"

                Expect.isTrue
                    (match anchorError (PublicKeyAnchor.ofJwk key.KeyId (jwk.ToJsonString())) with
                     | UnsupportedKey _ -> true
                     | _ -> false)
                    "use enc"

            testCase "a JWK whose kid names another key id"
            <| fun () ->
                let key = publicKey (party "peer-key-v1" EcdsaP256)

                Expect.equal
                    (anchorError (PublicKeyAnchor.ofJwk "a-different-label" key.Jwk))
                    (KeyIdMismatch("a-different-label", "peer-key-v1"))
                    "one key under two names is refused"

            testCase "a P-256 point that is not on the curve"
            <| fun () ->
                let x = Array.init 32 (fun i -> byte (i + 1))
                let jwk = $"""{{"kty":"EC","crv":"P-256","x":"{b64u x}","y":"{b64u x}"}}"""

                Expect.isTrue
                    (match anchorError (PublicKeyAnchor.ofJwk "k" jwk) with
                     | MalformedKey _ -> true
                     | _ -> false)
                    "an off-curve point is malformed"

            testCase "malformed inputs"
            <| fun () ->
                let key = publicKey (party "peer-key-v1" EcdsaP256)

                let malformed (r: Result<PublicKeyAnchor, PublicKeyAnchorError>) =
                    match anchorError r with
                    | MalformedKey _ -> true
                    | _ -> false

                Expect.isTrue (malformed (PublicKeyAnchor.ofPem "k" "not a key")) "no PEM block"
                Expect.isTrue (malformed (PublicKeyAnchor.ofPem "k" (key.Pem + key.Pem))) "two blocks"

                Expect.isTrue
                    (malformed (
                        PublicKeyAnchor.ofPem "k" "-----BEGIN PUBLIC KEY-----\nAAAA\n-----END PUBLIC KEY-----\n"
                    ))
                    "not a SubjectPublicKeyInfo"

                Expect.isTrue (malformed (PublicKeyAnchor.ofJwk "k" "{not json")) "not JSON"
                Expect.isTrue (malformed (PublicKeyAnchor.ofJwk "k" $"""{{"keys":[{key.Jwk}]}}""")) "a JWK set"
                Expect.isTrue (malformed (PublicKeyAnchor.ofJwk "k" """{"kty":"EC","crv":"P-256"}""")) "no coordinates"

            testCase "an empty key id"
            <| fun () ->
                let key = publicKey (party "peer-key-v1" EcdsaP256)
                Expect.equal (anchorError (PublicKeyAnchor.ofPem " " key.Pem)) EmptyKeyId "PEM"
                Expect.equal (anchorError (PublicKeyAnchor.ofJwk "" key.Jwk)) EmptyKeyId "JWK"

            testCase "a JWK naming a member twice is malformed, and the refusal repeats neither value"
            <| fun () ->
                let jwk = JsonNode.Parse((publicKey (party "peer-key-v1" Ed25519)).Jwk)
                let x = jwk["x"].GetValue<string>()
                let doubled = $"""{{"kty":"OKP","crv":"Ed25519","x":"{x}","x":"{x}"}}"""

                match anchorError (PublicKeyAnchor.ofJwk "k" doubled) with
                | MalformedKey _ as e ->
                    Expect.isFalse ((PublicKeyAnchorError.describe e).Contains x) "the key is not repeated"
                | e -> failtestf "expected MalformedKey; got %s" (PublicKeyAnchorError.describe e)

                // A private member named twice is refused by the same parse,
                // before any member is read: MalformedKey, not PrivateKeyMaterial.
                let secret = "c2VjcmV0LXNjYWxhcg"

                let privateTwice =
                    $"""{{"kty":"OKP","crv":"Ed25519","d":"{secret}","d":"{secret}"}}"""

                match anchorError (PublicKeyAnchor.ofJwk "k" privateTwice) with
                | MalformedKey _ as e ->
                    Expect.isFalse ((PublicKeyAnchorError.describe e).Contains secret) "the secret is not repeated"
                | e -> failtestf "expected MalformedKey; got %s" (PublicKeyAnchorError.describe e)

            testCase "a compressed P-256 point reaches the anchor of its uncompressed form"
            <| fun () ->
                use ec = ECDsa.Create(ECCurve.NamedCurves.nistP256)
                let q = ec.ExportParameters(false).Q
                let compressed = Array.append [| 0x02uy + (q.Y[31] &&& 1uy) |] q.X

                let fromCompressed =
                    PublicKeyAnchor.ofPem "k" (pemOfDer (p256SpkiOf compressed)) |> anchorOk

                let fromUncompressed =
                    PublicKeyAnchor.ofPem "k" (ec.ExportSubjectPublicKeyInfoPem()) |> anchorOk

                Expect.equal
                    (PublicKeyAnchor.fingerprint fromCompressed)
                    (PublicKeyAnchor.fingerprint fromUncompressed)
                    "one key, one fingerprint, whichever point encoding carried it"
        ]

        testList "hostile text is refused as data, never thrown" [
            testCase "no entry in the table throws from, or builds an anchor in, either constructor"
            <| fun () ->
                let failures = [
                    for name, text in hostileTexts () do
                        for route, build in [ "ofPem", PublicKeyAnchor.ofPem; "ofJwk", PublicKeyAnchor.ofJwk ] do
                            match
                                (try
                                    Choice1Of2(build "k" text)
                                 with ex ->
                                     Choice2Of2 ex)
                            with
                            | Choice1Of2(Error _) -> ()
                            | Choice1Of2(Ok _) -> $"{route} built an anchor from {name}"
                            | Choice2Of2 ex -> $"{route} threw {ex.GetType().Name} on {name}"
                ]

                Expect.isEmpty failures "every hostile input is a typed refusal"
        ]

        testList "one key id, one key" [
            testCase "two anchors with one key id and different keys are refused, never first- or last-wins"
            <| fun () ->
                let a = publicKey (party "shared-id" EcdsaP256)
                let b = publicKey (party "shared-id" EcdsaP256)
                let anchorA = PublicKeyAnchor.ofPem "shared-id" a.Pem |> anchorOk
                let anchorB = PublicKeyAnchor.ofPem "shared-id" b.Pem |> anchorOk

                match PublicKeyArtefactVerifier.tryCreate [ anchorA; anchorB ] with
                | Ok _ -> failtest "a conflicting set must be refused"
                | Error e ->
                    let expected =
                        [ PublicKeyAnchor.fingerprint anchorA; PublicKeyAnchor.fingerprint anchorB ]
                        |> List.sort

                    Expect.equal e (ConflictingAnchors("shared-id", expected)) "names the id and both keys"

                Expect.throwsT<ArgumentException>
                    (fun () -> PublicKeyArtefactVerifier.create [ anchorB; anchorA ] |> ignore)
                    "create fails the composition"

            testCase "the same key listed twice under one id is one anchor"
            <| fun () ->
                let peer = party "peer-key-v1" EcdsaP256
                let verifier = PublicKeyArtefactVerifier.create [ pemAnchor peer; pemAnchor peer ]
                Expect.equal (verify verifier artefact (sign peer artefact)) (Ok()) "a duplicate is harmless"
        ]

        testList "firstOf falls through on UnknownKey only" [
            testCase "an empty list answers UnknownKey"
            <| fun () ->
                let signature = sign (party "peer-key-v1" EcdsaP256) artefact

                expectRefused
                    (UnknownKey "peer-key-v1")
                    (verify (ArtefactVerifier.firstOf []) artefact signature)
                    "nobody holds the key"

            testCase "UnknownKey passes to the next verifier"
            <| fun () ->
                let peer = party "peer-key-v1" EcdsaP256
                let own = party "own-key" EcdsaP256

                let composed =
                    ArtefactVerifier.firstOf [
                        DefaultArtefactVerifier.create own.Store
                        PublicKeyArtefactVerifier.create [ pemAnchor peer ]
                    ]

                Expect.equal (verify composed artefact (sign own artefact)) (Ok()) "the own store answers its own key"
                Expect.equal (verify composed artefact (sign peer artefact)) (Ok()) "the anchors answer the peer's"

            testCase "a bad signature under a known key never falls through"
            <| fun () ->
                let peer = party "peer-key-v1" EcdsaP256
                let impostor = party "peer-key-v1" EcdsaP256

                // The impostor's own store would accept its signature; the
                // anchor set, asked first, knows the key id and refuses.
                let composed =
                    ArtefactVerifier.firstOf [
                        PublicKeyArtefactVerifier.create [ pemAnchor peer ]
                        DefaultArtefactVerifier.create impostor.Store
                    ]

                expectRefused Tampered (verify composed artefact (sign impostor artefact)) "the first refusal is final"

            testCase "every verdict but UnknownKey is final"
            <| fun () ->
                let signature = sign (party "peer-key-v1" EcdsaP256) artefact
                let mutable laterAsked = false

                for verdict in
                    [
                        Error Tampered
                        Error(MalformedSignature "x")
                        Error(UnsupportedAlgorithm "x")
                        Ok()
                    ] do
                    laterAsked <- false

                    let composed =
                        verifierOf [
                            (fun () -> verdict)
                            (fun () ->
                                laterAsked <- true
                                Ok())
                        ]
                        |> ArtefactVerifier.firstOf

                    Expect.equal (verify composed artefact signature) verdict "the first answer stands"
                    Expect.isFalse laterAsked "nothing after it is asked"

            testCase "a verifier that raises is not an answer; the exception propagates"
            <| fun () ->
                let signature = sign (party "peer-key-v1" EcdsaP256) artefact

                let composed =
                    verifierOf [
                        (fun () -> raise (InvalidOperationException "verifier fault"))
                        (fun () -> Ok())
                    ]
                    |> ArtefactVerifier.firstOf

                match composed.Verify(artefact, signature) |> Async.Catch |> Async.RunSynchronously with
                | Choice2Of2(:? InvalidOperationException) -> ()
                | Choice2Of2 ex -> failtestf "the verifier's own exception must surface; got %s" (ex.GetType().Name)
                | Choice1Of2 verdict -> failtestf "a raising verifier must not yield a verdict; got %A" verdict
        ]

        testList "a deploy record sealed by one deployment, checked by another" [
            let sealedUnder (keyId: string) =
                let store = TestSecretStore() :> ISecretStore

                let provider =
                    ApplicationSigning.inProcess store (InMemoryAuditLog()) keyId EcdsaP256 "system"

                let sealer = DeployRecordSealer.ofProvider provider
                let bytes = Encoding.UTF8.GetBytes $"deploy record sealed under {keyId}"

                let seal =
                    match sealer.Seal bytes |> Async.RunSynchronously with
                    | Ok seal -> seal
                    | Error e -> failtestf "sealing must succeed; got %s" e

                let key = provider.Signer.VerifyKey() |> Async.RunSynchronously
                bytes, seal, PublicKeyAnchor.ofPem key.KeyId key.Pem |> anchorOk

            /// The relying party: its own empty store, and only the anchors.
            let checkWith (anchors: PublicKeyAnchor list) bytes seal =
                let provider = {
                    ApplicationSigning.inProcess
                        (TestSecretStore() :> ISecretStore)
                        (InMemoryAuditLog())
                        "relying-party"
                        EcdsaP256
                        "system" with
                        Verifier = PublicKeyArtefactVerifier.create anchors
                }

                (DeployRecordSealer.ofProvider provider).VerifySeal(bytes, seal)
                |> Async.RunSynchronously

            testCase "verifies with anchors A and B, and not with B alone"
            <| fun () ->
                let bytes, seal, anchorA = sealedUnder "deploy-key-a"
                let _, _, anchorB = sealedUnder "deploy-key-b"
                Expect.equal (checkWith [ anchorA; anchorB ] bytes seal) (Ok()) "A's seal verifies under A's anchor"
                Expect.isError (checkWith [ anchorB ] bytes seal) "B's anchor does not verify A's seal"

            testCase "a store that re-binds A's key id to another key does not move the anchor"
            <| fun () ->
                let _, _, anchorA = sealedUnder "deploy-key-a"
                // Another store, the same key id, a different key.
                let bytes, seal, rebound = sealedUnder "deploy-key-a"

                Expect.notEqual
                    (PublicKeyAnchor.fingerprint rebound)
                    (PublicKeyAnchor.fingerprint anchorA)
                    "the store holds a new key under the old id"

                Expect.isError (checkWith [ anchorA ] bytes seal) "the anchor pins A's key, not its label"
                Expect.equal (checkWith [ rebound ] bytes seal) (Ok()) "the control: the new key's own anchor verifies"
        ]
    ]