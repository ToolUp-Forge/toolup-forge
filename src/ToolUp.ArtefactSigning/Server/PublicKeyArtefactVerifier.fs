// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

namespace ToolUp.ArtefactSigning

open System
open System.Security.Cryptography
open System.Collections.Generic
open System.Formats.Asn1
open System.Text
open System.Text.Json
open System.Text.Json.Nodes
open Org.BouncyCastle.Asn1
open Org.BouncyCastle.Asn1.EdEC
open Org.BouncyCastle.Asn1.X509
open Org.BouncyCastle.Asn1.X9
open Org.BouncyCastle.Crypto.Parameters
open Org.BouncyCastle.Security

// ─── Verifying against a registered public key ─────────────────────────
//
// `DefaultArtefactVerifier` resolves a signature's key from THIS
// deployment's `ISecretStore`, so it can check only signatures this
// deployment made. A relying party checking another party's signature
// holds that party's PUBLIC key and nothing else. This file is that
// party's verifier: a value-typed set of anchors (key id -> public key,
// with the algorithm the key fixes), and a composition that puts it beside
// the own-store verifier.
//
// **The key decides the algorithm, never the signature.** An anchor's
// algorithm is read from the key itself (P-256 -> ES256, Ed25519 ->
// EdDSA) when the anchor is built. A JWS header naming any other `alg`,
// `none` included, is refused before any crypto runs, and so is a
// signature record whose `Algorithm` disagrees — so neither the header nor
// the record can steer which primitive checks the bytes.
//
// **A key id is a label.** It selects the anchor; it proves nothing. What
// verifies is the key material, and `PublicKeyAnchor.fingerprint` names
// that material so a relying party can pin the key rather than the label.

/// Why a public key, or a set of anchors, could not be anchored. Every case
/// is decided when the anchor is built, never when a signature is checked.
///
/// No case carries the offered key text: a refused input may be a private
/// key, and an error message is the last place it should be repeated.
type PublicKeyAnchorError =
    /// The key id is empty or whitespace. A signature selects its anchor by
    /// key id, so an anchor without one could never be selected.
    | EmptyKeyId
    /// The input is not a readable public key: not PEM, not JSON, not a
    /// SubjectPublicKeyInfo, or a point that is not on its curve.
    | MalformedKey of reason: string
    /// The input holds PRIVATE key material (a private-key PEM block, or a
    /// JWK carrying `d`). Refused outright; the material is neither kept
    /// nor echoed.
    | PrivateKeyMaterial
    /// A readable public key this package does not sign with (RSA, another
    /// curve, Ed448), or a JWK whose `alg` / `use` contradicts the key.
    | UnsupportedKey of reason: string
    /// A JWK's own `kid` names a different key id from the one the anchor
    /// is built under. One key under two names is an ambiguity, not a
    /// convenience.
    | KeyIdMismatch of keyId: string * declared: string
    /// Two anchors in one set share a key id but hold different keys. The
    /// set is refused rather than letting either one win.
    | ConflictingAnchors of keyId: string * fingerprints: string list

/// Rendering for `PublicKeyAnchorError`.
module PublicKeyAnchorError =
    /// A one-line description, safe to log: it never contains key material.
    let describe =
        function
        | EmptyKeyId -> "an anchor needs a non-empty key id"
        | MalformedKey reason -> $"not a readable public key: {reason}"
        | PrivateKeyMaterial -> "the input holds private key material; an anchor takes a public key only"
        | UnsupportedKey reason -> $"unsupported key: {reason}"
        | KeyIdMismatch(keyId, declared) -> $"the key declares key id '{declared}', not '{keyId}'"
        | ConflictingAnchors(keyId, fingerprints) ->
            let joined = String.Join(", ", fingerprints)
            $"key id '{keyId}' is anchored to more than one key ({joined})"

/// One public verification key, bound to the key id a signature names it
/// by and to the algorithm the key fixes. Built only through
/// `PublicKeyAnchor.ofPem` / `PublicKeyAnchor.ofJwk`, so every anchor in
/// existence is a parsed, supported, public key. Compared by value.
type PublicKeyAnchor = private {
    AnchorKeyId: string
    AnchorAlgorithm: SigningAlgorithm
    /// SubjectPublicKeyInfo DER, re-exported from the parsed key, so
    /// one key has one encoding whatever form it arrived in.
    Spki: byte[]
    /// The `Jws.verify` key convention: SPKI DER for ECDSA, the raw
    /// 32-byte key for Ed25519.
    VerifyKey: byte[]
} with

    /// The key id a signature selects this anchor by.
    member this.KeyId = this.AnchorKeyId

    /// The algorithm this key verifies under — fixed by the key, never by
    /// the signature.
    member this.Algorithm = this.AnchorAlgorithm

/// Building and naming public-key anchors.
module PublicKeyAnchor =

    let private ed25519SpkiPrefix = [|
        0x30uy
        0x2auy
        0x30uy
        0x05uy
        0x06uy
        0x03uy
        0x2buy
        0x65uy
        0x70uy
        0x03uy
        0x21uy
        0x00uy
    |]

    let private p256Oid = X9ObjectIdentifiers.Prime256v1

    let private build keyId algorithm spki verifyKey : PublicKeyAnchor = {
        AnchorKeyId = keyId
        AnchorAlgorithm = algorithm
        Spki = spki
        VerifyKey = verifyKey
    }

    /// Canonical SPKI for a P-256 point, exported by the BCL exactly as the
    /// in-process signer exports its own keys.
    let private p256Spki (x: byte[]) (y: byte[]) : byte[] =
        use ec = ECDsa.Create()

        ec.ImportParameters(ECParameters(Curve = ECCurve.NamedCurves.nistP256, Q = ECPoint(X = x, Y = y)))

        ec.ExportSubjectPublicKeyInfo()

    /// A supported SubjectPublicKeyInfo nests three deep, and one with
    /// explicit EC parameters five. The DER reader below recurses once per
    /// level, so nesting past this bound is refused before it reads a byte:
    /// a few kilobytes of nested SEQUENCEs would otherwise exhaust the stack.
    let private maxDerDepth = 8

    /// Walks the encoding iteratively and answers whether every constructed
    /// value sits within `maxDerDepth`. Unreadable encodings answer false.
    let private withinDerDepth (der: byte[]) : bool =
        try
            let pending = Stack<AsnReader * int>()
            pending.Push(AsnReader(ReadOnlyMemory der, AsnEncodingRules.BER), 1)
            let mutable within = true

            while within && pending.Count > 0 do
                let reader, depth = pending.Pop()

                while within && reader.HasData do
                    let tag = reader.PeekTag()

                    if not tag.IsConstructed then
                        reader.ReadEncodedValue() |> ignore
                    elif depth >= maxDerDepth then
                        within <- false
                    else
                        pending.Push(reader.ReadSequence(Nullable tag), depth + 1)

            within
        with _ ->
            false

    /// The single parser: a SubjectPublicKeyInfo DER document in, a
    /// supported anchor out. Both `ofPem` and `ofJwk` reduce to this, so a
    /// key reaches the same anchor, and the same fingerprint, by either
    /// route.
    let private ofSpki (keyId: string) (der: byte[]) : Result<PublicKeyAnchor, PublicKeyAnchorError> =
        let sequence =
            if not (withinDerDepth der) then
                Error(MalformedKey "not a DER SubjectPublicKeyInfo")
            else
                try
                    Ok(Asn1Sequence.GetInstance(Asn1Object.FromByteArray der))
                with _ ->
                    Error(MalformedKey "not a DER SubjectPublicKeyInfo")

        match sequence with
        | Error e -> Error e
        // PKCS#8 and SEC 1 private keys both open with a version INTEGER;
        // a SubjectPublicKeyInfo opens with its AlgorithmIdentifier.
        | Ok s when s.Count > 0 && (s[0] :? DerInteger) -> Error PrivateKeyMaterial
        | Ok s ->
            let info =
                try
                    Ok(SubjectPublicKeyInfo.GetInstance s)
                with _ ->
                    Error(MalformedKey "not a DER SubjectPublicKeyInfo")

            match info with
            | Error e -> Error e
            | Ok info ->
                let oid = info.Algorithm.Algorithm

                if oid.Equals EdECObjectIdentifiers.id_Ed25519 then
                    try
                        let key = PublicKeyFactory.CreateKey info :?> Ed25519PublicKeyParameters
                        let raw = key.GetEncoded()
                        Ok(build keyId Ed25519 (Array.append ed25519SpkiPrefix raw) raw)
                    with _ ->
                        Error(MalformedKey "not a valid Ed25519 public key")
                elif oid.Equals X9ObjectIdentifiers.IdECPublicKey then
                    match info.Algorithm.Parameters with
                    | :? DerObjectIdentifier as curve when curve.Equals p256Oid ->
                        try
                            // The BouncyCastle key constructor refuses a point
                            // that is not on the curve; the BCL then re-exports
                            // the canonical uncompressed encoding.
                            let key = PublicKeyFactory.CreateKey info :?> ECPublicKeyParameters
                            let q = key.Q.Normalize()
                            let spki = p256Spki (q.AffineXCoord.GetEncoded()) (q.AffineYCoord.GetEncoded())
                            Ok(build keyId EcdsaP256 spki spki)
                        with _ ->
                            Error(MalformedKey "not a valid P-256 public key")
                    | :? DerObjectIdentifier as curve ->
                        Error(UnsupportedKey $"EC curve {curve.Id}; only P-256 (ES256) is supported")
                    | _ -> Error(UnsupportedKey "EC key with explicit curve parameters; name the P-256 curve")
                elif oid.Equals Org.BouncyCastle.Asn1.Pkcs.PkcsObjectIdentifiers.RsaEncryption then
                    Error(UnsupportedKey "RSA; only P-256 (ES256) and Ed25519 (EdDSA) are supported")
                elif oid.Equals EdECObjectIdentifiers.id_Ed448 then
                    Error(UnsupportedKey "Ed448; only P-256 (ES256) and Ed25519 (EdDSA) are supported")
                else
                    Error(UnsupportedKey $"key algorithm {oid.Id}")

    let private checkKeyId (keyId: string) : Result<unit, PublicKeyAnchorError> =
        if String.IsNullOrWhiteSpace keyId then
            Error EmptyKeyId
        else
            Ok()

    /// The PEM parse, with no key-id rule: the one parser behind `ofPem` and
    /// the internal key-id-free entry point.
    let private pemToAnchor (keyId: string) (pem: string) : Result<PublicKeyAnchor, PublicKeyAnchorError> =
        let text = if isNull pem then "" else pem

        if text.Contains("PRIVATE KEY-----", StringComparison.OrdinalIgnoreCase) then
            Error PrivateKeyMaterial
        else
            let mutable fields = PemFields()

            if not (PemEncoding.TryFind(text.AsSpan(), &fields)) then
                Error(MalformedKey "no PEM block found")
            else
                let slice (range: Range) =
                    let struct (offset, length) = range.GetOffsetAndLength text.Length
                    text.Substring(offset, length)

                let label = slice fields.Label
                let rest = text.Substring(fields.Location.End.GetOffset text.Length)
                let mutable further = PemFields()

                if label <> "PUBLIC KEY" then
                    Error(UnsupportedKey $"a '{label}' PEM block; expected a SubjectPublicKeyInfo 'PUBLIC KEY' block")
                elif PemEncoding.TryFind(rest.AsSpan(), &further) then
                    Error(MalformedKey "more than one PEM block; an anchor holds one key")
                else
                    let der = Convert.FromBase64String(slice fields.Base64Data)
                    ofSpki keyId der

    /// Build an anchor from a SubjectPublicKeyInfo PEM
    /// (`-----BEGIN PUBLIC KEY-----`), the form the signing-key endpoint
    /// serves. Line endings, surrounding text and whitespace in the base64
    /// body do not change the result. Exactly one `PUBLIC KEY` block is
    /// accepted; any private-key block in the text refuses the whole input.
    let ofPem (keyId: string) (pem: string) : Result<PublicKeyAnchor, PublicKeyAnchorError> =
        match checkKeyId keyId with
        | Error e -> Error e
        | Ok() -> pemToAnchor keyId pem

    /// `ofPem` without the key-id rule, for a caller that selects its key by
    /// other means (the DSSE verifier matches an envelope's `keyid`, which
    /// the format does not require to be non-empty). The anchor's key id is
    /// empty and must not be used. Same refusals, same typed errors.
    let internal ofPemUnlabelled (pem: string) : Result<PublicKeyAnchor, PublicKeyAnchorError> = pemToAnchor "" pem

    /// A JWK's top-level members, each string value decoded once, here.
    /// `None` marks a member whose value is not a string. Every way JSON
    /// text can be hostile (malformed, too deep, a member named twice at
    /// any depth, an escape that is not valid UTF-16) is refused inside this
    /// one parse, never later when a member is read, and the refusal
    /// repeats nothing from the input.
    let private jwkMembers (jwk: string) : Result<Map<string, string option>, PublicKeyAnchorError> =
        try
            use document =
                JsonDocument.Parse(
                    (if isNull jwk then "" else jwk),
                    JsonDocumentOptions(AllowDuplicateProperties = false)
                )

            let root = document.RootElement

            if root.ValueKind <> JsonValueKind.Object then
                Error(MalformedKey "a JWK is a JSON object")
            else
                // The parse has refused any name given twice, escaped or not,
                // so the map loses nothing.
                root.EnumerateObject()
                |> Seq.map (fun p ->
                    p.Name,
                    (if p.Value.ValueKind = JsonValueKind.String then
                         Some(p.Value.GetString())
                     else
                         None))
                |> Map.ofSeq
                |> Ok
        with _ ->
            Error(MalformedKey "not a well-formed JSON object with unique member names and valid strings")

    let private tryString
        (members: Map<string, string option>)
        (name: string)
        : Result<string option, PublicKeyAnchorError> =
        match members.TryFind name with
        | None -> Ok None
        | Some(Some s) -> Ok(Some s)
        | Some None -> Error(MalformedKey $"JWK member '{name}' is not a string")

    let private coordinate (o: Map<string, string option>) (name: string) : Result<byte[], PublicKeyAnchorError> =
        match tryString o name with
        | Error e -> Error e
        | Ok None -> Error(MalformedKey $"JWK has no '{name}'")
        | Ok(Some s) ->
            try
                match Base64Url.decode s with
                | bytes when bytes.Length = 32 -> Ok bytes
                | bytes -> Error(MalformedKey $"JWK '{name}' is {bytes.Length} bytes, expected 32")
            with _ ->
                Error(MalformedKey $"JWK '{name}' is not base64url")

    /// The RFC 7518 / 8037 private members. Their presence alone refuses
    /// the JWK; their values are never read.
    let private privateMembers = [ "d"; "p"; "q"; "dp"; "dq"; "qi"; "oth"; "k" ]

    /// Build an anchor from a JSON Web Key (RFC 7517): `kty` `EC` with
    /// `crv` `P-256`, or `kty` `OKP` with `crv` `Ed25519` — the form the
    /// signing-key endpoint serves. An `alg` or `kid` the JWK declares must
    /// agree with the key and with `keyId`; a `use` other than `sig` is
    /// refused. A JWK set is refused: pass one key.
    let ofJwk (keyId: string) (jwk: string) : Result<PublicKeyAnchor, PublicKeyAnchorError> =
        match checkKeyId keyId with
        | Error e -> Error e
        | Ok() ->
            match jwkMembers jwk with
            | Error e -> Error e
            | Ok o when privateMembers |> List.exists o.ContainsKey -> Error PrivateKeyMaterial
            | Ok o when o.ContainsKey "keys" -> Error(MalformedKey "a JWK set; pass one key")
            | Ok o ->
                let member' = tryString o

                match member' "kty", member' "crv", member' "alg", member' "kid", member' "use" with
                | Error e, _, _, _, _
                | _, Error e, _, _, _
                | _, _, Error e, _, _
                | _, _, _, Error e, _
                | _, _, _, _, Error e -> Error e
                | Ok kty, Ok crv, Ok alg, Ok kid, Ok use' ->
                    let key =
                        match kty, crv with
                        | Some "EC", Some "P-256" ->
                            match coordinate o "x", coordinate o "y" with
                            | Ok x, Ok y ->
                                try
                                    Ok(EcdsaP256, p256Spki x y)
                                with _ ->
                                    Error(MalformedKey "not a valid P-256 public key")
                            | Error e, _
                            | _, Error e -> Error e
                        | Some "OKP", Some "Ed25519" ->
                            coordinate o "x"
                            |> Result.map (fun x -> Ed25519, Array.append ed25519SpkiPrefix x)
                        | Some "EC", Some other
                        | Some "OKP", Some other ->
                            Error(UnsupportedKey $"curve {other}; only P-256 (ES256) and Ed25519 (EdDSA) are supported")
                        | Some other, _ -> Error(UnsupportedKey $"key type {other}")
                        | None, _ -> Error(MalformedKey "JWK has no 'kty'")

                    match key with
                    | Error e -> Error e
                    | Ok(algorithm, spki) ->
                        match alg, kid, use' with
                        | Some a, _, _ when a <> SigningAlgorithm.jwsAlg algorithm ->
                            Error(
                                UnsupportedKey
                                    $"the JWK declares alg '{a}' for a {SigningAlgorithm.jwsAlg algorithm} key"
                            )
                        | _, Some k, _ when k <> keyId -> Error(KeyIdMismatch(keyId, k))
                        | _, _, Some u when u <> "sig" -> Error(UnsupportedKey $"the JWK declares use '{u}', not 'sig'")
                        | _ -> ofSpki keyId spki

    /// `sha256:` and 64 lowercase hex digits over the key's
    /// SubjectPublicKeyInfo DER. The same key gives the same fingerprint
    /// whether it arrived as PEM or JWK, and whatever its line endings. The
    /// key id is not part of it: the fingerprint names the key, not the
    /// label.
    let fingerprint (anchor: PublicKeyAnchor) : string =
        "sha256:" + Convert.ToHexString(SHA256.HashData anchor.Spki).ToLowerInvariant()

    /// The key bytes `Jws.verify` takes for this anchor.
    let internal verifyKey (anchor: PublicKeyAnchor) : byte[] = anchor.VerifyKey

/// `IArtefactVerifier` over a set of public-key anchors.
///
/// A signature selects its anchor by `KeyId`. A key id no anchor carries is
/// `UnknownKey` — never a fallback to another anchor, and the one answer
/// `ArtefactVerifier.firstOf` passes on to the next verifier. Under a known
/// key id the JWS header must name the anchor's algorithm and the
/// signature's own key id, and must not declare `crit`; otherwise the
/// signature is refused without running any crypto.
///
/// Holds nothing but the anchors it was built over and does no I/O, so it
/// verifies offline and is stateless between calls (GP 12 rule 4).
module PublicKeyArtefactVerifier =

    /// The header members the pin reads. `Jws.decode` already refused a
    /// header it cannot parse or whose `alg` this package does not know.
    let private headerOf (encodedHeader: string) : Result<string * string option * bool, VerificationError> =
        try
            match JsonNode.Parse(Encoding.UTF8.GetString(Base64Url.decode encodedHeader)) with
            | :? JsonObject as header ->
                let alg = header["alg"].GetValue<string>()

                let kid =
                    match header["kid"] with
                    | null -> None
                    | node -> Some(node.GetValue<string>())

                Ok(alg, kid, header.ContainsKey "crit")
            | _ -> Error(MalformedSignature "the JWS header is not a JSON object")
        with ex ->
            Error(MalformedSignature ex.Message)

    let private verifyUnder
        (anchor: PublicKeyAnchor)
        (artefact: byte[])
        (signature: ArtefactSignature)
        : Result<unit, VerificationError> =
        let pinned = SigningAlgorithm.jwsAlg anchor.Algorithm

        if signature.Algorithm <> anchor.Algorithm then
            Error(VerificationError.UnsupportedAlgorithm(SigningAlgorithm.jwsAlg signature.Algorithm))
        else
            match Jws.decode signature.DetachedJws with
            | Error e -> Error e
            | Ok decoded ->
                match headerOf decoded.EncodedHeader with
                | Error e -> Error e
                | Ok(alg, _, _) when alg <> pinned -> Error(VerificationError.UnsupportedAlgorithm alg)
                | Ok(_, _, true) ->
                    Error(MalformedSignature "the JWS header declares 'crit', which this verifier does not honour")
                | Ok(_, None, _) -> Error(MalformedSignature "the JWS header names no key id")
                | Ok(_, Some kid, _) when kid <> signature.KeyId ->
                    Error(MalformedSignature $"the JWS header names key id '{kid}', the signature '{signature.KeyId}'")
                | Ok _ -> Jws.verify decoded (PublicKeyAnchor.verifyKey anchor) artefact

    /// Build a verifier over `anchors`, refusing a set in which one key id
    /// names two different keys (`ConflictingAnchors`). The same key listed
    /// twice under one id is one anchor; one key under two ids is two
    /// labels for it, and both verify.
    let tryCreate (anchors: PublicKeyAnchor list) : Result<IArtefactVerifier, PublicKeyAnchorError> =
        let conflict =
            anchors
            |> List.groupBy _.KeyId
            |> List.tryPick (fun (keyId, group) ->
                match group |> List.map PublicKeyAnchor.fingerprint |> List.distinct |> List.sort with
                | [ _ ] -> None
                | fingerprints -> Some(ConflictingAnchors(keyId, fingerprints)))

        match conflict with
        | Some e -> Error e
        | None ->
            let byKeyId = anchors |> List.map (fun a -> a.KeyId, a) |> Map.ofList

            Ok
                { new IArtefactVerifier with
                    member _.Verify(artefact, signature) = async {
                        match byKeyId.TryFind signature.KeyId with
                        | None -> return Error(UnknownKey signature.KeyId)
                        | Some anchor -> return verifyUnder anchor artefact signature
                    }
                }

    /// Build a verifier over `anchors`. A set in which one key id names two
    /// different keys is a composition error, and this raises
    /// `ArgumentException` naming the key id and both fingerprints, so the
    /// deployment fails at start rather than letting either key win. Use
    /// `tryCreate` to receive that refusal as data.
    let create (anchors: PublicKeyAnchor list) : IArtefactVerifier =
        match tryCreate anchors with
        | Ok verifier -> verifier
        | Error e -> raise (ArgumentException(PublicKeyAnchorError.describe e, nameof anchors))

/// Composition of `IArtefactVerifier`s.
module ArtefactVerifier =

    /// Ask each verifier in turn; the first answer that is not
    /// `UnknownKey` is the answer. Only `UnknownKey` — "I hold no key under
    /// that id" — passes to the next verifier: a bad signature, a refused
    /// algorithm or a malformed JWS under a key a verifier DOES hold is
    /// final, so a later verifier can never overrule an earlier refusal.
    /// The list order is precedence: where two verifiers hold the same key
    /// id the first one decides, and a signature under the other's key is
    /// refused, never accepted. An empty list answers `UnknownKey`. A
    /// verifier that raises is not an answer: the exception propagates,
    /// exactly as it would uncomposed, and nothing after it is asked.
    let firstOf (verifiers: IArtefactVerifier list) : IArtefactVerifier =
        { new IArtefactVerifier with
            member _.Verify(artefact, signature) =
                let rec ask (remaining: IArtefactVerifier list) = async {
                    match remaining with
                    | [] -> return Error(UnknownKey signature.KeyId)
                    | verifier :: rest ->
                        match! verifier.Verify(artefact, signature) with
                        | Error(UnknownKey _) -> return! ask rest
                        | verdict -> return verdict
                }

                ask verifiers
        }