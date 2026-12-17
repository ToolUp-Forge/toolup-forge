# Migration — Phase 1737: a composition declares a signed start

> **Valid as of SDK 0.52.0.** This page records the release it shipped in; it is not rewritten as the API moves.

**Status:** additive. The composition profile moves to `server-app-host` 8.17. One setting, one start-up check and two
public functions are added; no existing type, member or verdict changes. Ships in the release after 0.52.0.

**Affected:** an evaluator that reduces a composition to a forge host; a deployment that sets
`TOOLUP_ACCEPT_UNSEALED_START`; a tool that reads `spec/` pinned at 8.16. A composition that declares no signed start
encodes byte for byte as before, with the same verdict and the same meaning.

## What changes

- The node kind **`signedStart`** (§P3.28), at most one, under the root: `profile` (`standard`, the default, or
  `verified`), `lowestLevel` (`attributed`, the default, `isolated-signer` or `runtime-quoted`) and `trustedKeys`, one
  or two fingerprints, each `sha256:` and the 64 lowercase hex digits of the SHA-256 of the key's SubjectPublicKeyInfo
  DER. It carries no policy: a declared start refuses on any verdict but `verified` or `verified-unrecorded`.
- Two classes: no `trustedKeys` is **`signed-start-key-absent`** (§P4.126); an empty list, a value that is not a
  fingerprint, a key named twice or a third key is **`signed-start-key-malformed`** (§P4.127).
- The setting **`TOOLUP_ACCEPT_UNSEALED_START`** (bool, default false). True in a local loopback run, a host with a
  signed start may start with no sealed deploy record; its verdict stays `unsealed`. True anywhere else (a container, a
  Kubernetes pod, more than one replica, any listen address off loopback however it is set, `ASPNETCORE_URLS` and
  `Kestrel:Endpoints` included, a public base URL), the start-up check `unsealed-start` refuses the start with an
  error, whether or not the composition declares a signed start.
- `BootVerificationPreflight.mayStartUnsealed config` answers whether a run with no record may start unsealed, with the
  reason, naming the setting, when it may not. It reads the configuration only; the start-up check also judges the
  listener's resolved addresses. `ServerBinding.notLocalLoopback config` is the loopback line, moved from the fact
  tier's private copy; the signer guard and the new check both draw it, and it answers as before.

## What a deployment supplies

The sealed deploy record, its sealed composition binding, the build transcript, a retirement where one exists, and
the public key of each trusted key. A composition carries none of them.

## What an evaluator does

1. After every other composition step, run `BootVerificationPreflight.runWithRetirement` over
   `ServerApp.compositionManifest` with `Policy = RefuseOnDrift`, the declared `Profile`, and
   `MinimumLevel = Some` the declared level. Under `verified`, compose the audited gates and the execution check.
2. Build the verifying keys from the supplied public keys with `PublicKeyAnchor.ofPem` or `PublicKeyAnchor.ofJwk`,
   keep only those whose `PublicKeyAnchor.fingerprint` is declared, and give the sealer a verifier from
   `PublicKeyArtefactVerifier.create` over those keys only, never one that resolves a key id from a store. A supplied
   key whose fingerprint is not declared is set aside, never used to verify, and does not by itself stop the start. A
   declared key with no supplied material does not stop the start if the seals verify under the other. The start is
   refused only when no supplied key is a declared one. The sealer is `DeployRecordSealer.ofProvider` over a signing
   provider whose `Verifier` is that verifier.
3. With no record supplied, call `mayStartUnsealed`: on `Ok`, run under `Standard` and `LogAndServe`; on `Error`,
   refuse with its reason. It sees the configuration only, so never serve on it alone: serve only a host whose
   start-up checks passed, since `unsealed-start` refuses a listener off loopback that the configuration does not
   show. A supplied record always gets step 1, whatever the setting says.

## What a tool does

Raise the pin from 8.16 to 8.17. The registry gains a node kind, two vocabularies and two classes; the manifest gains
`signed-start` and four reject vectors; the environment profile gains one setting, judged by `validate-config`.
