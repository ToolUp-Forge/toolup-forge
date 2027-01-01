// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.Platform.Tests.InProcess.EncryptedSecretStoreTests

open System
open System.Security.Cryptography
open System.Text
open Expecto
open ToolUp.Platform
open ToolUp.Platform.Config
open ToolUp.Platform.Config.EncryptedSecretStore
open ToolUp.Platform.Infra
open ToolUp.Platform.Infra.ResilientSecretStore
open ToolUp.Platform.Infra.TransientFault
open ToolUp.Platform.Secrets
open ToolUp.Platform.Testing
open ToolUp.Platform.Tests.Contracts

// ─── Fixtures ────────────────────────────────────────────────────────

let private masterKey = Array.init 32 byte
let private otherKey = Array.init 32 (fun i -> byte (255 - i))

/// Written for ("team-a", "API_KEY") under `masterKey` by the store as it was
/// before version 2 existed.
let private version1Envelope =
    "VE9FTqtqmhu1Oc5TELSrMK8is5WAhjSk+HqZaQEoYAiyeAYnp+UK6e4F+mFCXKeAYRDTdJ6eGQ=="

let private version1Plaintext = "sk-written-by-version-1"

/// An envelope built byte by byte, so the layout is pinned by something other
/// than the code that writes it.
let private sealAs (header: string) (nonce: byte[]) (aad: byte[]) (plaintext: string) =
    let pt = Encoding.UTF8.GetBytes plaintext
    let ct = Array.zeroCreate pt.Length
    let tag = Array.zeroCreate 16
    use gcm = new AesGcm(masterKey, 16)
    gcm.Encrypt(nonce, pt, ct, tag, aad)
    Convert.ToBase64String(Array.concat [ Encoding.ASCII.GetBytes header; nonce; ct; tag ])

let private encrypted (inner: ISecretStore) =
    EncryptedSecretStore(inner, Some masterKey) :> ISecretStore

let private migrating (inner: ISecretStore) =
    EncryptedSecretStore(inner, Some masterKey, allowLegacyPlaintext = true) :> ISecretStore

let private rawValue (inner: ISecretStore) scope key = async {
    let! raw = inner.GetSecret(scope, key)
    return Expect.wantSome raw $"{scope}/{key} is stored"
}

/// Write through the encrypted store and hand back the stored bytes.
let private storedBytes (inner: TestSecretStore) scope key value = async {
    let! written = (encrypted inner).SetSecret(scope, key, value)
    Expect.isOk written "the write is accepted"
    let! raw = rawValue inner scope key
    return Convert.FromBase64String raw
}

/// The read raises `CryptographicException` naming the scope and key. `None`
/// would be worse than the ciphertext: a caller that creates a missing key
/// answers it by overwriting the damaged one.
let private refusal (store: ISecretStore) scope key = async {
    let! outcome = store.GetSecret(scope, key) |> Async.Catch

    match outcome with
    | Choice2Of2(:? CryptographicException as ex) ->
        Expect.stringContains ex.Message $"'{key}'" "the refusal names the key"
        Expect.stringContains ex.Message $"'{scope}'" "the refusal names the scope"
        return ex
    | Choice2Of2 ex -> return failtestf "expected a CryptographicException, got %A" ex
    | Choice1Of2 value -> return failtestf "expected a refusal, got %A" value
}

let private expectRefused store scope key = async {
    let! _ = refusal store scope key
    return ()
}

let private withEnvironment (name: string) (value: string) (body: Async<unit>) = async {
    try
        Environment.SetEnvironmentVariable(name, value)
        do! body
    finally
        Environment.SetEnvironmentVariable(name, null)
}

let private uniqueName () =
    "K" + Guid.NewGuid().ToString("N").ToUpperInvariant()

// ─── Tests ───────────────────────────────────────────────────────────

let tests =
    testList "EncryptedSecretStore" [
        ISecretStoreContract.tests "EncryptedSecretStore" (fun () -> encrypted (TestSecretStore()))

        // ── What opens ───────────────────────────────────────────────

        testCaseAsync "an envelope an earlier version wrote still opens"
        <| async {
            let inner = TestSecretStore()
            inner.Seed("team-a", "API_KEY", version1Envelope)
            let! value = (encrypted inner).GetSecret("team-a", "API_KEY")
            Expect.equal value (Some version1Plaintext) "the version 1 envelope opens"
        }

        testCaseAsync "a version 1 envelope whose nonce reads as the version 2 marker still opens"
        <| async {
            let inner = TestSecretStore()
            inner.Seed("team-a", "K", sealAs "TOEN" "AAD2-random-"B [||] "sk-unlucky-nonce")
            let! value = (encrypted inner).GetSecret("team-a", "K")
            Expect.equal value (Some "sk-unlucky-nonce") "the marker alone does not make it version 2"
        }

        testCaseAsync "a version 2 envelope binds the length-prefixed scope and key"
        <| async {
            let aad =
                Array.concat [ [| 0uy; 0uy; 0uy; 6uy |]; "team-a"B; [| 0uy; 0uy; 0uy; 7uy |]; "API_KEY"B ]

            let inner = TestSecretStore()
            inner.Seed("team-a", "API_KEY", sealAs "TOENAAD2" (RandomNumberGenerator.GetBytes 12) aad "sk-bound")
            let! value = (encrypted inner).GetSecret("team-a", "API_KEY")
            Expect.equal value (Some "sk-bound") "the envelope built by hand opens"
        }

        // ── What does not open ───────────────────────────────────────

        testCaseAsync "no single altered bit of an envelope is ever read"
        <| async {
            let inner = TestSecretStore()
            let! version2 = storedBytes inner "team-a" "K" "sk-live"

            for intact in [ version2; Convert.FromBase64String version1Envelope ] do
                for bit in 0 .. intact.Length * 8 - 1 do
                    let altered = Array.copy intact
                    altered[bit / 8] <- altered[bit / 8] ^^^ (1uy <<< (bit % 8))
                    inner.Seed("team-a", "K", Convert.ToBase64String altered)
                    do! expectRefused (encrypted inner) "team-a" "K"
        }

        testCaseAsync "a damaged envelope is refused even where legacy plaintext is allowed"
        <| async {
            let inner = TestSecretStore()
            let! intact = storedBytes inner "team-a" "K" "sk-live"
            let text = Convert.ToBase64String intact
            let altered = Array.copy intact
            altered[altered.Length - 1] <- altered[altered.Length - 1] ^^^ 1uy

            for damaged in
                [
                    Convert.ToBase64String altered
                    Convert.ToBase64String intact[..30]
                    Convert.ToBase64String intact[..3] + "AAAA"
                    text[.. text.Length - 2]
                    text[..4]
                    "  " + text[..20] + "!" + text[21..]
                    text.Insert(3, "\n")[.. text.Length - 3]
                ] do
                inner.Seed("team-a", "K", damaged)
                do! expectRefused (migrating inner) "team-a" "K"
        }

        testCaseAsync "an envelope encrypted under another master key is refused"
        <| async {
            let inner = TestSecretStore()
            let other = EncryptedSecretStore(inner, Some otherKey) :> ISecretStore
            let! _ = other.SetSecret("team-a", "K", "sk-live")
            do! expectRefused (encrypted inner) "team-a" "K"
            inner.Seed("team-a", "API_KEY", version1Envelope)
            do! expectRefused other "team-a" "API_KEY"
        }

        testCaseAsync "an envelope copied to another scope or key is refused"
        <| async {
            let inner = TestSecretStore()

            for (fromScope, fromKey), (toScope, toKey) in
                [
                    ("team-b", "K"), ("team-a", "K")
                    ("team-a", "K"), ("team-a", "OTHER")
                    ("ab", "c"), ("a", "bc")
                    ("a", ""), ("", "a")
                ] do
                let! _ = storedBytes inner fromScope fromKey "sk-of-the-owner"
                let! raw = rawValue inner fromScope fromKey
                inner.Seed(toScope, toKey, raw)
                do! expectRefused (encrypted inner) toScope toKey
                let! own = (encrypted inner).GetSecret(fromScope, fromKey)
                Expect.equal own (Some "sk-of-the-owner") "the original still opens where it was written"
        }

        testCaseAsync "a refusal carries neither the value nor a cause a retry policy would act on"
        <| async {
            let inner = TestSecretStore()
            inner.Seed("team-a", "K", "sk-stored-in-the-clear")
            let! plaintext = refusal (encrypted inner) "team-a" "K"
            Expect.isFalse (plaintext.Message.Contains "sk-stored-in-the-clear") "the value is not in the message"

            let damaged = version1Envelope[.. version1Envelope.Length - 2]
            inner.Seed("team-a", "K", damaged)
            let! envelope = refusal (encrypted inner) "team-a" "K"
            Expect.isFalse (envelope.Message.Contains damaged[..12]) "the envelope is not in the message"

            for ex in [ plaintext; envelope ] do
                Expect.isNull ex.InnerException "no inner exception"
                Expect.isFalse (TransientFaultPolicy.defaultTransientClassifier ex) "not classed as transient"
        }

        // ── No master key ────────────────────────────────────────────

        testCaseAsync "with no master key plaintext is read and an envelope is refused"
        <| async {
            let inner = TestSecretStore()
            let store = EncryptedSecretStore(inner, None) :> ISecretStore
            let! _ = store.SetSecret("team-a", "PLAIN", "sk-dev")
            let! value = store.GetSecret("team-a", "PLAIN")
            Expect.equal value (Some "sk-dev") "plaintext round-trips"
            inner.Seed("team-a", "API_KEY", version1Envelope)
            do! expectRefused store "team-a" "API_KEY"
        }

        testCaseAsync "with no master key a value that reads as an envelope is not accepted"
        <| async {
            let inner = TestSecretStore()
            let store = EncryptedSecretStore(inner, None) :> ISecretStore
            let! written = store.SetSecret("team-a", "K", version1Envelope)
            Expect.isError written "it could not be read back"
            let! stored = (inner :> ISecretStore).GetSecret("team-a", "K")
            Expect.isNone stored "nothing was written"
        }

        // ── Plaintext beside a master key ────────────────────────────

        testCaseAsync "stored plaintext is read only where legacy plaintext is allowed, and the next write encrypts it"
        <| async {
            let inner = TestSecretStore()
            inner.Seed("team-a", "K", "sk-legacy")
            do! expectRefused (encrypted inner) "team-a" "K"

            let! legacy = (migrating inner).GetSecret("team-a", "K")
            Expect.equal legacy (Some "sk-legacy") "the opt-in reads it"
            let! _ = (migrating inner).SetSecret("team-a", "K", legacy.Value)
            let! migrated = (encrypted inner).GetSecret("team-a", "K")
            Expect.equal migrated (Some "sk-legacy") "the strict store reads it once re-written"
        }

        testCaseAsync "a secret supplied as an environment variable is read beside a master key"
        <| async {
            use dir = TempDir.create "encrypted-secret-store"
            let files = FileSecretStore.FileSecretStore(baseDir = dir.Path) :> ISecretStore
            let key = uniqueName ()
            let scope = "team-" + key.ToLowerInvariant()

            for scopeId, variable in
                [
                    ScopeKey.PlatformContainer, key
                    scope, $"TOOLUP_{scope.Replace('-', '_').ToUpperInvariant()}_{key}"
                ] do
                do!
                    withEnvironment
                        variable
                        "sk-from-the-environment"
                        (async {
                            let! value = (encrypted files).GetSecret(scopeId, key)
                            Expect.equal value (Some "sk-from-the-environment") "the environment's value is read"

                            let! _ = files.SetSecret(scopeId, key, "sk-planted-in-the-file")
                            do! expectRefused (encrypted files) scopeId key
                        })
        }

        // ── What a caller sees ───────────────────────────────────────

        testCaseAsync "a resolver that creates a missing key does not replace a damaged one"
        <| async {
            let inner = TestSecretStore()
            let scope, key = ScopeKey.PlatformContainer, "encryption/master.key"
            let! intact = storedBytes inner scope key (Convert.ToBase64String otherKey)
            intact[40] <- intact[40] ^^^ 1uy
            let damaged = Convert.ToBase64String intact
            inner.Seed(scope, key, damaged)

            let resolver = SingleKeyResolver.create (encrypted inner)
            let! outcome = resolver.ResolveKeyById "_platform/master/v1" |> Async.Catch

            match outcome with
            | Choice2Of2(:? CryptographicException) -> ()
            | other -> failtestf "expected the refusal to reach the caller, got %A" other

            let! after = rawValue inner scope key
            Expect.equal after damaged "the stored key is untouched"
        }

        testCaseAsync "the composed store refuses once, and its retry policy does not repeat the read"
        <| async {
            let held = TestSecretStore()
            held.Seed("team-a", "K", version1Envelope[.. version1Envelope.Length - 2])
            let mutable reads = 0

            let inner =
                { new ISecretStore with
                    member _.GetSecret(scopeId, key) =
                        reads <- reads + 1
                        (held :> ISecretStore).GetSecret(scopeId, key)

                    member _.SetSecret(scopeId, key, value) =
                        (held :> ISecretStore).SetSecret(scopeId, key, value)

                    member _.DeleteSecret(scopeId, key) =
                        (held :> ISecretStore).DeleteSecret(scopeId, key)

                    member _.ListKeys scopeId = (held :> ISecretStore).ListKeys scopeId
                }

            let retrying = {
                TransientFaultPolicy.identity with
                    MaxRetries = 3
                    RetryClassifier = TransientFaultPolicy.defaultTransientClassifier
            }

            let composed =
                ToolUp.Platform.Compose.Server.composeSecretStore
                    (Some(encrypted inner))
                    (WithResiliencePolicy retrying)

            do! expectRefused composed "team-a" "K"
            Expect.equal reads 1 "one read, no retry"
        }

        // ── Rotation ─────────────────────────────────────────────────

        testCaseAsync "rotation opens both versions, binds what it writes, and leaves the rest alone"
        <| async {
            let inner = TestSecretStore()
            let! _ = storedBytes inner "team-a" "V2" "sk-v2"
            let! foreign = storedBytes inner "team-b" "K" "sk-of-team-b"
            let moved = Convert.ToBase64String foreign
            inner.Seed("team-a", "V1", version1Envelope)
            inner.Seed("team-a", "PLAIN", "sk-legacy")
            inner.Seed("team-a", "MOVED", moved)

            let! outcomes = rotateScope inner masterKey otherKey "team-a" Logger.silent
            let summary = summariseRotation outcomes
            Expect.equal (summary.Rotated, summary.Unchanged, summary.Failed) (2, 2, 0) "both envelopes rotated"

            let rotated = EncryptedSecretStore(inner, Some otherKey) :> ISecretStore
            let! v1 = rotated.GetSecret("team-a", "V1")
            let! v2 = rotated.GetSecret("team-a", "V2")
            Expect.equal (v1, v2) (Some version1Plaintext, Some "sk-v2") "both open under the new key"

            let! plain = rawValue inner "team-a" "PLAIN"
            let! stillMoved = rawValue inner "team-a" "MOVED"
            Expect.equal (plain, stillMoved) ("sk-legacy", moved) "plaintext and the copied envelope are untouched"

            let! bound = rawValue inner "team-a" "V1"
            inner.Seed("team-b", "V1", bound)
            do! expectRefused rotated "team-b" "V1"

            let! again = rotateScope inner masterKey otherKey "team-a" Logger.silent
            Expect.equal (summariseRotation again).Unchanged 4 "a second run changes nothing"
        }

        testCaseAsync "rotating onto the same key binds a version 1 envelope"
        <| async {
            let inner = TestSecretStore()
            inner.Seed("team-a", "API_KEY", version1Envelope)
            inner.Seed("team-b", "API_KEY", version1Envelope)
            let! unbound = (encrypted inner).GetSecret("team-b", "API_KEY")
            Expect.equal unbound (Some version1Plaintext) "a version 1 envelope opens under any scope"

            let! _ = rotateScope inner masterKey masterKey "team-a" Logger.silent
            let! bound = rawValue inner "team-a" "API_KEY"
            let! value = (encrypted inner).GetSecret("team-a", "API_KEY")
            Expect.equal value (Some version1Plaintext) "the value is unchanged"
            inner.Seed("team-b", "API_KEY", bound)
            do! expectRefused (encrypted inner) "team-b" "API_KEY"
        }
    ]