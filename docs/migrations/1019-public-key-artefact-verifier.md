# Migration — Phase 1019: a relying party verifies an artefact against a registered public key

> **Valid as of SDK 0.52.0.** This page records the release it shipped in; it is not rewritten as the API moves.

**Status:** additive. New public surface in `ToolUp.ArtefactSigning`; no existing type, member or behaviour changes.
Ships in the release after 0.52.0.

**Affected:** code that verifies another party's `ArtefactSignature` (a detached JWS) with an `IArtefactVerifier` it
wrote by hand over that party's PEM or JWK. A deployment that verifies only its own signatures is unaffected:
`DefaultArtefactVerifier` still resolves keys from its own `ISecretStore`, exactly as before.

## What is new

| Surface | What it does |
|---|---|
| `PublicKeyAnchor.ofPem keyId pem` / `PublicKeyAnchor.ofJwk keyId jwk` | build an anchor from a peer's public key, the two forms `/_platform/signing-key/{keyId}` serves. Returns `Result<PublicKeyAnchor, PublicKeyAnchorError>`. |
| `PublicKeyAnchor.fingerprint` | `sha256:` and 64 lowercase hex digits over the key's SubjectPublicKeyInfo DER: one key, one fingerprint, from PEM or JWK. |
| `PublicKeyArtefactVerifier.create anchors` | an `IArtefactVerifier` over the anchors. `tryCreate` returns the same refusal as data. |
| `ArtefactVerifier.firstOf verifiers` | asks each verifier in turn and passes on only `UnknownKey`. |

Everything that can be wrong with an anchor is refused when it is built, not when a signature is checked: a private key
(`PrivateKeyMaterial`, never echoed), a key this package does not sign with (`UnsupportedKey`: RSA, P-384, Ed448), a JWK
whose `alg`, `use` or `kid` contradicts the key or the key id, and unreadable input (`MalformedKey`). A set in which one
key id names two different keys is `ConflictingAnchors`; `create` raises `ArgumentException` for it, so the deployment
fails at start rather than letting either key win.

## What the verifier refuses

The anchor's key fixes the algorithm (P-256 is `ES256`, Ed25519 is `EdDSA`). A JWS header naming any other `alg`,
`none` included, a signature record whose `Algorithm` disagrees, a header whose `kid` is absent or differs from the
record's `KeyId`, and a header declaring `crit` are all refused before any crypto runs. A key id no anchor carries is
`UnknownKey`, never a fallback to another anchor.

## Replacing a hand-written verifier

```fsharp skip=fragment
open ToolUp.ArtefactSigning

// The peer's public key, as its signing-key endpoint served it.
let anchor =
    match PublicKeyAnchor.ofPem peerKey.KeyId peerKey.Pem with
    | Ok anchor -> anchor
    | Error e -> failwith (PublicKeyAnchorError.describe e)

// Own signatures from the store, peers' from their anchors.
let verifier =
    ArtefactVerifier.firstOf [
        DefaultArtefactVerifier.create secrets
        PublicKeyArtefactVerifier.create [ anchor ]
    ]
```

Delete the hand-written `IArtefactVerifier`. A provider takes the composed verifier unchanged
(`{ provider with Verifier = verifier }`), so `ApplicationSigning.create` and `DeployRecordSealer.ofProvider` verify
peer-signed payloads and deploy-record seals through it.

**Order is precedence.** Where two verifiers hold the same key id, the first decides, and a signature made under the
other's key is refused, never accepted. Pin a peer by its key's fingerprint, not by its key id: the key id is a label
the signer chose. See [the signing key story](../security/signing-key-story.md#verifying-a-peers-signature).
