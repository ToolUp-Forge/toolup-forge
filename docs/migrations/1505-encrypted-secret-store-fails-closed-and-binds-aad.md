# The encrypted secret store refuses what it cannot open

> **Valid as of SDK 0.57.0.** This page records the release it shipped in; it is not rewritten as the API moves.

**Ships in:** ToolUp.Platform.Server.Config (`EncryptedSecretStore`, `rotateScope`), so also `SecretStore.fromEnv` and
everything composed over them (Phase 1505).

**Affected:** a deployment that composes `EncryptedSecretStore`, directly or through `SecretStore.fromEnv`. The SDK's
default `FileSecretStore` and the vault companions are unchanged.

## What a deployment loses on upgrade

Each of these returned a value before and now raises `CryptographicException` naming the scope and key:

1. **Plaintext beside a master key.** A secret stored before `TOOLUP_SECRETS_MASTER_KEY` was set, or typed by hand into
   `secrets.json`, `secrets-{scope}.json` or `~/.toolup/secrets.json`. An empty placeholder value counts. Migrate these
   **before** the upgraded process starts (below). A secret supplied as an environment variable is still read.
2. **An encrypted value that does not open:** altered, cut short, or encrypted under another master key. The store used
   to hand back the base64 text as if it were the secret. Set the secret again, or restore the key it was encrypted under.
3. **An encrypted value with no master key configured.** Same change, same remedy.

`GetSecret` raises rather than answering `None`, because callers that create a missing key would overwrite the damaged one.
With no master key, `SetSecret` also answers `Error` for a value that itself reads as an encrypted envelope.

**There is no rollback, and no mixed fleet.** New writes use envelope version 2. An earlier SDK cannot open it and
treats its text as the secret. Back up the store, stop every old instance, then migrate and start the new ones.

## Migrating

Run this once, with the process environment and working directory of the deployment, for `_platform` and every `user-…`
and `team-…` scope you hold (for `FileSecretStore`, one per `secrets-{scope}.json`):

```fsharp
let files = FileSecretStore.FileSecretStore() :> ISecretStore
let key = Option.get (EncryptedSecretStore.masterKeyFromEnvironment ()) // raises when unset or malformed
let legacy = EncryptedSecretStore.EncryptedSecretStore(files, Some key, allowLegacyPlaintext = true) :> ISecretStore

let migrate (scope: string) = async {
    let! names = files.ListKeys scope

    for name in names do
        match! legacy.GetSecret(scope, name) with
        | None -> ()
        | Some value ->
            match! legacy.SetSecret(scope, name, value) with
            | Ok() -> ()
            | Error e -> failwith $"{scope}/{name}: {e}"
}
```

It encrypts plaintext and re-writes version 1 envelopes as version 2. It stops at a value that does not open, naming it.
Then delete the plaintext left in `~/.toolup/secrets.json`. `allowLegacyPlaintext` is a constructor argument, default
`false`; do not leave it on in a running deployment, since it lets anyone who can write the store supply a secret.

Callers of `EncryptedSecretStore(inner, masterKey)` compile unchanged, and must be recompiled.

## What version 2 binds

The scope and key are authenticated with the value, so an envelope copied to another scope or key does not open. To
move or rename a secret, read it and set it through the store; copying the file entry no longer works.

**Version 1 is still read, and is bound to nothing.** A version 1 envelope, including one in an old backup, opens under
any scope and key for as long as its master key is in use. Re-writing it under the same key removes it from the store
only. To retire every copy, rotate to a **new** key with `rotateScope`, which reads both versions and writes version 2.

## Operating it

- **Rotation:** stop the deployment while `rotateScope` runs and until it restarts with the new key. A process holding
  the old key now raises on a rotated secret, where it used to return the ciphertext.
- **A circuit breaker over the store** (`ServerApp.withSecretResilience` with a `Threshold`) counts a refusal as a
  failure, so repeated reads of one damaged secret can open it for all of them. A refusal is never retried. To keep
  refusals out of the count, put the resilience inside:
  `EncryptedSecretStore(ResilientSecretStore(inner, policy), key)`.

## Verifying

`src/ToolUp.Platform.Tests/InProcess/EncryptedSecretStoreTests.fs` pins each statement above about what opens and what
is refused.
