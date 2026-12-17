# Migration — Phase 1738: a composition selects the signer of its grounding certificates

> **Valid as of SDK 0.52.0.** This page records the release it shipped in; it is not rewritten as the API moves.

**Status:** additive. The composition profile moves to `server-app-host` 8.16. No runtime type, member or behaviour
changes, and no public API moves. Ships in the release after 0.52.0.

**Affected:** an evaluator that reduces a composition to a forge host, and a tool that reads `spec/registry.json` or
`spec/fixtures/manifest.json` pinned at 8.15. A composition that selects no signer is unaffected: it encodes byte for
byte as before, with the same verdict and the same meaning.

## What changes

- `companionSelection.slot` registers **`artefactSigner`** (§P2.3): the host's detached signatures, by which its
  grounding certificates are signed. Its `impl` is opaque. forge's four signers reduce to `DefaultArtefactSigner.create`
  (`ToolUp.ArtefactSigning`, in process, its key pair in the composed secret store), `AwsKmsArtefactSigner.create`,
  `AzureKeyVaultArtefactSigner.create` and `GoogleCloudKmsArtefactSigner.create`, each registered as the host's
  `IArtefactSigner` service, which the fact tier's certificate issuer resolves.
- Two refusal classes: a signer selected in a composition with no fact tier is **`artefact-signer-without-tier`**
  (§P4.124), and a second signer is **`artefact-signer-duplicate`** (§P4.125). A selection anywhere but under the root's
  `serverConfig` stays `containment-invalid`.
- §P9.3 states that `slot:artefactSigner` demands no dependency. The environment profile's data changes only its
  version.

## Which key

A composition never carries a key, a key id or a key address, and **selecting a signer gives a deployment no key**.

| Run | Signs with |
|---|---|
| a local loopback run, `TOOLUP_GROUNDING_CERTIFICATE_SIGNING_KEY` unset | an in-process development key, whichever signer is selected |
| any other run | the key the setting names; the start is refused while it is unset or blank |
| any run, the setting naming a key the signer does not report | nothing: the start is refused |

## What an evaluator does

1. Reduce the selection to one signer, registered as an instance of `IArtefactSigner`, never through a factory: the
   start-up check (`grounding-certificate-signer`) compares the key a signer reports with the setting only for an
   instance.
2. When the setting is unset at start, compose the in-process signer over a development key id of its own choosing, in
   place of the signer `impl` names. When it is set, compose the signer `impl` names over that key. The check then
   refuses the first outside a local loopback run, so a deployment that forgot the setting does not start.
3. Refuse the two new classes on read, and treat an `impl` naming no signer it ships as a build failure, not a
   refusal (core §5.3).

## What a tool does

Raise the pin from 8.15 to 8.16. A reader of the registry meets one more slot token and two more refusal classes; a
reader of the manifest meets three vectors: `artefact-signer`, `reject-artefact-signer-without-tier` and
`reject-artefact-signer-duplicate`.
