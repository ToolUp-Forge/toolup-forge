# A deployed host names the key its grounding certificates are signed with

> **Valid as of SDK 0.50.0.** This page records the release it shipped in; it is not rewritten as the API moves.

**Ships in:** ToolUp.Platform.Core (`ConfigKeys.Names.groundingCertificateSigningKey`, `ConfigKeys.judgedByPosture`),
ToolUp.Facts.Server (the `grounding-certificate-signer` preflight the fact tier registers), and the composition profile
`server-app-host` 8.9 (`spec/environment-profile.json`). Ships in the release after 0.50.0 (Phase 1585).

**Affected:** a deployment whose fact tier signs grounding certificates with a composed `IArtefactSigner` and that runs
anywhere other than a local loopback run; a tool that reads `spec/environment-profile.json` pinned at 8.8.

## What changes

`TOOLUP_GROUNDING_CERTIFICATE_SIGNING_KEY` is a new setting: the key id of the signer that signs grounding
certificates, exactly as the signer's `KeyId()` reports it. For the in-process signer
(`ApplicationSigning.inProcess`, `DefaultArtefactSigner`) that is the `ISecretStore` key id it was built over; for a
key-management signer it is the key name or id it was built over.

The fact tier now registers a configuration validator, `grounding-certificate-signer`, which the boot preflight and
`--validate-config` both run:

- **A local loopback run** may leave the key unset: the development signer its composition provides stands.
- **Any other host** whose fact tier signs with a composed signer **refuses to start** with the key unset or blank,
  naming why it is not a local loopback run and the remedy. A host is not one when it runs in a container
  (`DOTNET_RUNNING_IN_CONTAINER=true`) or a Kubernetes pod, declares more than one replica, binds its listener off
  loopback (`SERVER_BIND_ADDRESS`) or has a public base URL.
- **In any run**, a key set to something other than the key the composed signer reports refuses to start. A signer
  registered by a factory is judged by presence alone; register the signer as an instance
  (`ApplicationSigning.registerProvider` does) for the key to be compared.
- A fact tier with no signer composed issues no signed certificate and needs no key, as before.

The setting is not a secret (it names a key, never holds one) and may be set in a deployment configuration manifest.

## What to do

1. Read the key in the composition root and build the signer over it, so the two cannot disagree:

   ```fsharp
   let keyId =
       ConfigResolution.tryValue ConfigKeys.Names.groundingCertificateSigningKey
       |> Option.defaultValue "grounding-certificates-dev"
   ```

2. Set it in every deployed environment, then check before you start the server:

   ```powershell
   $env:TOOLUP_GROUNDING_CERTIFICATE_SIGNING_KEY = 'grounding-certificates-2026'
   dotnet MyApp.Server.dll --validate-config        # exits 1 while a deployed host signs with no named key
   ```

3. A tool that resolves an environment contract from `spec/environment-profile.json` raises its pin from 8.8 to 8.9:
   the data gains one setting, whose rule is `{"check":"validate-config"}`, the first rule naming a check rather than a
   token pattern. A reader that cannot run the check reports the rule as not judged.
