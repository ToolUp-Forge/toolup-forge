# Migration — Phase 1743: a composition declares a model it hosts itself

> **Valid as of SDK 0.54.0 and `ToolUp.AIProviders.SelfHosted` 0.40.11.** This page records the release it shipped in;
> it is not rewritten as the API moves.

**Status:** additive. The composition profile moves to `server-app-host` 8.23. No type, member or verdict of forge
changes; the profile gains a node kind, a vocabulary, nine refusal classes and one setting a composition names.

**Affected:** an evaluator that reduces a composition to a forge host; a deployment that runs its own model server; a
tool that reads `spec/` pinned at 8.22, or resolves environment contracts from its data. A composition that declares no
self-hosted model encodes byte for byte as before, with the same verdict, the same demands and the same meaning.

## What changes

- **A new node kind, `selfHostedModel`** (§P3.29), the child of an `aiProvider` selection: the server's `address`, or
  the `addressSetting` the deployment supplies it in; the `model` the server reports; the `weights` as `sha256:` and
  64 lowercase hexadecimal digits (the file's digest, or that of a sorted `sha256sum` listing of several files); and
  optionally the `keySecret` its key is held under, a name and never a value, and its `abilities` (`tools`, `vision`,
  `constrainedAnswers`, `streaming`).
- **Nine refusal classes** (§P4.129 to §P4.137): `self-hosted-model-misplaced`, `-duplicate`, `-address-invalid`
  (including a user, password, query or fragment), `-name-invalid`, `-weights-malformed`, `-malformed`,
  `-beside-provider`, `-funded`, and `-address-unresolved` for a start whose address setting gives no address.
- **The demand.** `slot:aiProvider` no longer selects a selection that declares a self-hosted model, so such a
  composition demands no inference service. The selector's spelling is unchanged: a reader still matching it the 8.22
  way over-demands, never under-demands. `MODEL_ADDRESS_SETTING` joins the settings a composition names, required and
  not secret.

## What to do

An evaluator: compose `SelfHostedProvider.create` over the composed secret store and the declared settings, refuse the
start on an `Error` (naming each with `SelfHostedSettingError.describe`), pass
`DefaultAIProviderFactory.singleProvider (SelfHostedProvider.descriptor settings) provider` as the AI tier's factory,
compose no other model provider, and register `SelfHostedProviderHealth.create` as a health check. Read an address
setting once, at start. A deployment: run the server, store the key under the named secret, and admit the server's
origin in the egress policy.

## Not covered

What the declared weights prove: nothing reads them, and a server reports a name only. A key secret absent from the
store does not stop the start: each call fails, and the readiness probe reports the server not ready. The Azure
provider's address, and a composition's whole outbound allow-list, are not part of this change.
