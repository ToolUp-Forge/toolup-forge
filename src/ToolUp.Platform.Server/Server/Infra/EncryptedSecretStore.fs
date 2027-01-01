module ToolUp.Platform.Config.EncryptedSecretStore

open System
open System.Buffers.Binary
open System.Security.Cryptography
open System.Text
open ToolUp.Platform
open ToolUp.Platform.Infra
open ToolUp.Platform.Secrets

// ─── Envelope format ─────────────────────────────────────────────
//
// Version 2, the format written:
//   base64( MAGIC || VERSION2 (4) || nonce (12) || ciphertext (N) || tag (16) )
//   with the scope and key as associated data, each length-prefixed
// Version 1, still read:
//   base64( MAGIC || nonce (12) || ciphertext (N) || tag (16) )
//   with no associated data, so it opens under any scope and key
//
// `MAGIC` (4 bytes `TOEN`) tells the store's own envelopes from plaintext.
// A version 1 nonce is random and sits where the version 2 marker does, so
// the marker is four bytes wide, and an envelope that carries it but does
// not open as version 2 is tried as version 1. That second try admits
// nothing else: a version 2 tag covers associated data version 1 lacks.
//
// AES-GCM with a 32-byte (AES-256) master key and per-secret random
// 12-byte nonce. Authentication tag is 16 bytes. The master key is
// read from the `TOOLUP_SECRETS_MASTER_KEY` environment variable
// (base64-encoded). When the env var is absent the wrapper passes
// plaintext through — useful for development, logged at startup so
// production environments don't silently miss the protection.

let private Magic = "TOEN"B
let private Version2Marker = "AAD2"B
let private NonceLen = 12
let private TagLen = 16

/// Every base64 rendering of `Magic` and what follows it starts like this.
/// Read off the text rather than the decoded bytes, so an envelope damaged
/// past decoding is still an envelope and not a plaintext value.
let private EnvelopePrefix = "VE9FT"

let private isEnvelope (stored: string) =
    // Base64 decoding skips white space, so the prefix test does too.
    stored
    |> Seq.filter (Char.IsWhiteSpace >> not)
    |> Seq.truncate EnvelopePrefix.Length
    |> Seq.toArray
    |> String
    |> (=) EnvelopePrefix

/// The scope and key a version 2 envelope is bound to. Each is preceded by
/// its length, so no two (scope, key) pairs share an encoding.
let private associatedData (scopeId: string) (key: string) : byte[] =
    let field (text: string) =
        let bytes = Encoding.UTF8.GetBytes text
        let length = Array.zeroCreate 4
        BinaryPrimitives.WriteInt32BigEndian(Span length, bytes.Length)
        Array.append length bytes

    Array.append (field scopeId) (field key)

let private seal (masterKey: byte[]) (scopeId: string) (key: string) (plaintext: string) : string =
    let pt = Encoding.UTF8.GetBytes plaintext
    let nonce = RandomNumberGenerator.GetBytes NonceLen
    let ct = Array.zeroCreate pt.Length
    let tag = Array.zeroCreate TagLen
    use gcm = new AesGcm(masterKey, TagLen)
    gcm.Encrypt(nonce, pt, ct, tag, associatedData scopeId key)
    Convert.ToBase64String(Array.concat [ Magic; Version2Marker; nonce; ct; tag ])

/// The plaintext of an envelope whose nonce starts at `nonceStart`; `None`
/// when it is too short or does not authenticate.
let private tryDecrypt (gcm: AesGcm) (envelope: byte[]) (nonceStart: int) (aad: byte[]) : string option =
    let ctStart = nonceStart + NonceLen
    let ctLen = envelope.Length - ctStart - TagLen

    if ctLen < 0 then
        None
    else
        let pt = Array.zeroCreate ctLen

        try
            gcm.Decrypt(
                ReadOnlySpan(envelope, nonceStart, NonceLen),
                ReadOnlySpan(envelope, ctStart, ctLen),
                ReadOnlySpan(envelope, ctStart + ctLen, TagLen),
                Span pt,
                ReadOnlySpan aad
            )

            Some(Encoding.UTF8.GetString pt)
        with :? AuthenticationTagMismatchException ->
            None

/// Open a stored envelope of either version for the scope and key it was
/// read from. `Error` says why it did not open, and never carries the value.
let private tryOpen (masterKey: byte[]) (scopeId: string) (key: string) (stored: string) : Result<string, string> =
    if not (isEnvelope stored) then
        Error "not an envelope"
    else
        try
            let envelope = Convert.FromBase64String stored
            use gcm = new AesGcm(masterKey, TagLen)

            let asVersion1 () =
                tryDecrypt gcm envelope Magic.Length [||]

            let opened =
                if not (envelope.AsSpan().StartsWith(ReadOnlySpan Magic)) then
                    None
                elif envelope.AsSpan(Magic.Length).StartsWith(ReadOnlySpan Version2Marker) then
                    tryDecrypt gcm envelope (Magic.Length + Version2Marker.Length) (associatedData scopeId key)
                    |> Option.orElseWith asVersion1
                else
                    asVersion1 ()

            match opened with
            | Some plaintext -> Ok plaintext
            | None ->
                Error
                    "it does not authenticate: it was altered or cut short, was encrypted under another master key, or was copied from another scope or key"
        with
        | :? FormatException -> Error "it is not valid base64"
        | :? CryptographicException as ex -> Error $"cryptographic failure: {ex.Message}"

// ─── Master-key sourcing ─────────────────────────────────────────

/// Phase 6l parser-tightening (gap #5). Distinguishes "set but malformed"
/// from "unset" so the validator's error message can be specific.
/// `Unset` — env var absent or empty.
/// `Malformed reason` — env var present but failed to produce a 32-byte
/// AES-256 key.
/// `Valid bytes` — 32 bytes ready for the AES-GCM cipher.
type MasterKeyResolution =
    | Unset
    | Malformed of reason: string
    | Valid of byte[]

/// Parse a base64-encoded master key. Returns `Valid bytes` only when
/// the decoded payload is exactly 32 bytes (AES-256); `Malformed reason`
/// for an unparseable base64 string or wrong-length decoded payload;
/// `Unset` for an empty / null input.
let parseMasterKeyDetailed (base64: string) : MasterKeyResolution =
    if String.IsNullOrEmpty base64 then
        Unset
    else
        try
            let bytes = Convert.FromBase64String base64

            if bytes.Length = 32 then
                Valid bytes
            else
                Malformed(sprintf "decoded to %d bytes (expected 32)" bytes.Length)
        with ex ->
            Malformed(sprintf "failed to base64-decode (%s)" ex.Message)

/// Parse a base64-encoded master key. Returns `Some key` only when the
/// decoded payload is exactly 32 bytes (AES-256); `None` for any other
/// shape, including unparseable base64. Callers SHOULD log a warning
/// when this returns None so misconfiguration is visible at startup.
let parseMasterKey (base64: string) : byte[] option =
    match parseMasterKeyDetailed base64 with
    | Valid bytes -> Some bytes
    | _ -> None

/// Read the master key from the `TOOLUP_SECRETS_MASTER_KEY` env var.
/// Returns `Unset` when the env var is unset / empty, `Malformed reason`
/// when set but unparseable / wrong length, `Valid bytes` when ready.
let masterKeyFromEnvironmentDetailed () : MasterKeyResolution =
    // Phase 698 — through the Phase-696 `ConfigResolution` seam. The key is
    // a SECRET, so the manifest lane is refused with no hatch and this stays
    // an environment read; going through the seam keeps one answer to "where
    // did this value come from" rather than one per reader.
    match ConfigResolution.tryValue ConfigKeys.Names.secretsMasterKey with
    | None -> Unset
    | Some value -> parseMasterKeyDetailed value

/// Read the master key from the `TOOLUP_SECRETS_MASTER_KEY` env var.
/// Returns `None` when the env var is unset, empty, not valid base64,
/// or the decoded payload is the wrong length.
let masterKeyFromEnvironment () : byte[] option =
    match masterKeyFromEnvironmentDetailed () with
    | Valid bytes -> Some bytes
    | _ -> None

/// Generate a fresh 32-byte master key, base64-encoded. Operators call
/// this once during deployment setup and set `TOOLUP_SECRETS_MASTER_KEY`
/// to the output. `rotateScope` moves stored secrets to a new key.
let generateMasterKey () : string =
    let bytes = RandomNumberGenerator.GetBytes 32
    Convert.ToBase64String bytes

// ─── Store implementation ────────────────────────────────────────

/// Wraps an inner `ISecretStore` with AES-GCM at-rest encryption.
///
/// - Get: an envelope is opened for the scope and key it was asked for
///   under. One that does not open (altered, encrypted under another
///   master key, copied from another scope or key, or read with no master
///   key configured) raises `CryptographicException` naming the scope and
///   key. It is never returned as the secret, and never reported as
///   `None`, which callers that create a missing key would answer by
///   writing over it.
/// - Get of a value that is not an envelope: with no master key it is
///   returned as it stands. With one it is refused the same way, unless
///   the process environment supplies that value for that scope and key
///   (`EnvironmentSecretStore`'s naming), or `allowLegacyPlaintext` is set.
/// - Set: when `masterKey` is present, encrypts before writing; when
///   absent, writes plaintext and relies on the inner store's at-rest
///   guarantees. Log a startup warning in the latter case.
/// - Delete: pure pass-through.
///
/// `allowLegacyPlaintext` (default `false`) returns stored plaintext while a
/// deployment that stored secrets before it had a master key re-writes them.
/// Leave it off otherwise: with it on, whoever can write to the inner store
/// can supply a secret without the master key. An envelope that does not open
/// is still refused, unless the damage reaches the prefix that marks it as one.
///
/// An envelope written by an earlier version is bound to no scope or key.
/// It is still read, and the next Set, or `rotateScope`, binds it.
///
/// Thread-safety mirrors the inner store — this type holds no mutable
/// state beyond the injected dependencies.
type EncryptedSecretStore(inner: ISecretStore, masterKey: byte[] option, ?allowLegacyPlaintext: bool) =
    let allowLegacyPlaintext = defaultArg allowLegacyPlaintext false

    // `FileSecretStore` answers from the environment when its files do not.
    // Nothing could have encrypted such a value, so it is not legacy plaintext.
    let environment = EnvironmentSecretStore.EnvironmentSecretStore() :> ISecretStore

    let refuse (scopeId: string) (key: string) (reason: string) =
        raise (
            CryptographicException
                $"The secret '{key}' in scope '{scopeId}' is refused: {reason}. The stored value is unchanged; setting the secret again replaces it."
        )

    interface ISecretStore with
        member _.GetSecret(scopeId, key) = async {
            let! stored = inner.GetSecret(scopeId, key)

            match stored, masterKey with
            | None, _ -> return None
            | Some raw, None when isEnvelope raw ->
                return
                    refuse
                        scopeId
                        key
                        "it is stored encrypted and there is no master key to open it (TOOLUP_SECRETS_MASTER_KEY unset or malformed)"
            | Some raw, None -> return Some raw
            | Some raw, Some mk when isEnvelope raw ->
                match tryOpen mk scopeId key raw with
                | Ok plaintext -> return Some plaintext
                | Error reason -> return refuse scopeId key $"its stored envelope does not open, because {reason}"
            | Some raw, Some _ when allowLegacyPlaintext -> return Some raw
            | Some raw, Some _ ->
                let! supplied = environment.GetSecret(scopeId, key)

                if supplied = Some raw then
                    return Some raw
                else
                    return
                        refuse
                            scopeId
                            key
                            "it is stored as plaintext although a master key is configured, and plaintext is read only by a store composed with allowLegacyPlaintext"
        }

        member _.SetSecret(scopeId, key, value) = async {
            match masterKey with
            | None when isEnvelope value ->
                return Error "a value that reads as an encrypted envelope cannot be stored without a master key"
            | None ->
                // No master key — write plaintext. Acceptable for dev;
                // production should set TOOLUP_SECRETS_MASTER_KEY.
                return! inner.SetSecret(scopeId, key, value)
            | Some mk ->
                let envelope = seal mk scopeId key value
                return! inner.SetSecret(scopeId, key, envelope)
        }

        member _.DeleteSecret(scopeId, key) = async { return! inner.DeleteSecret(scopeId, key) }

        // Enumeration passes through unchanged — the inner store
        // owns the key index. The encryption wrapper only touches
        // value bytes, not key names.
        member _.ListKeys(scopeId) = async { return! inner.ListKeys(scopeId) }

    /// Phase 457 — the declared form of the same fact `ProvidesEncryptionAtRest`
    /// carries below. The boolean answers a caller that already knows this
    /// is an `EncryptedSecretStore`; the declaration answers one that does
    /// not, which is every caller holding only an `ISecretStore`.
    ///
    /// The plaintext arm names the missing key rather than the wrapper,
    /// because "the encrypted store is not encrypting" is the sentence an
    /// operator has to be able to act on.
    interface ISecretStoreAtRestPosture with
        member _.AtRestPosture =
            match masterKey with
            | Some _ -> EncryptsAtRest "AES-256-GCM envelope under TOOLUP_SECRETS_MASTER_KEY"
            | None ->
                PlaintextAtRest
                    "EncryptedSecretStore has no master key (TOOLUP_SECRETS_MASTER_KEY unset or malformed), so values pass through to the inner store unencrypted"

    /// Phase 138 — does this wrapper actually encrypt at rest? True only
    /// when a master key is configured; with `masterKey = None` the
    /// wrapper is in plaintext-passthrough mode (see `SetSecret` above).
    /// Lets a config validator distinguish "encryption-capable store
    /// with a key" from "wrapper that silently writes plaintext", which
    /// the env-var-only `EncryptedSecretStoreModeValidator` cannot —
    /// and the default composition's raw `FileSecretStore` (no wrapper
    /// at all) reports `false` via the seam helper below.
    member _.ProvidesEncryptionAtRest = masterKey.IsSome

// ─── Rotation helper ─────────────────────────────────────────────

/// Per-secret outcome when rotating a scope. `Rotated` = decrypted
/// under the old key and re-encrypted under the new; `Unchanged` = not
/// an envelope (plaintext) or already under the new key (idempotent
/// re-runs); `Failed` = decryption or write failed.
type RotationOutcome =
    | Rotated of key: string
    | Unchanged of key: string * reason: string
    | Failed of key: string * reason: string

/// Re-encrypt every known secret in a scope from `oldMasterKey` to
/// `newMasterKey`, each bound to its scope and key. Takes the RAW inner
/// store (not an `EncryptedSecretStore` wrapper) so the rotation sees
/// envelope bytes directly — the wrapper would return the decrypted
/// plaintext.
///
/// Passing one key as both re-binds the envelopes an earlier version
/// wrote. A copy of such an envelope made before then, in a backup say,
/// still opens under any scope and key until the key itself is replaced.
///
/// Rotation proceeds key-by-key. Each secret's outcome is captured
/// in the returned list; the function does not stop on first error.
/// Values that don't decrypt under the old key (plaintext, already-
/// new-key, or mangled) stay as-is with an `Unchanged` outcome —
/// rotation is idempotent under re-runs and safe alongside legacy
/// plaintext secrets.
///
/// Typical operator flow:
/// 1. Read current `TOOLUP_SECRETS_MASTER_KEY` (the old key).
/// 2. Generate a new key via `generateMasterKey`.
/// 3. Call `rotateScope inner oldKey newKey scopeId logger` for each
///    scope (use `ISecretStore.ListKeys`-derived scope IDs, or
///    enumerate filesystem-backed scopes directly for FileSecretStore).
///    The logger receives one event per outcome so rotation runs are
///    auditable — Info on rotated, Debug on unchanged (idempotent
///    re-runs and plaintext legacy values), Warn on failed.
/// 4. Update the deployment's `TOOLUP_SECRETS_MASTER_KEY` env var
///    and restart the server.
let rotateScope
    (inner: ISecretStore)
    (oldMasterKey: byte[])
    (newMasterKey: byte[])
    (scopeId: string)
    (logger: ILogger)
    : Async<RotationOutcome list> =
    async {
        let! keys = inner.ListKeys scopeId
        let outcomes = System.Collections.Generic.List<RotationOutcome>()

        for key in keys do
            let! raw = inner.GetSecret(scopeId, key)

            match raw with
            | None ->
                logger.Debug $"Rotation: scope={scopeId} key={key} unchanged (missing on re-read)"
                outcomes.Add(Unchanged(key, "missing on re-read"))
            | Some stored ->
                match tryOpen oldMasterKey scopeId key stored with
                | Error reason ->
                    // Could be plaintext, wrong envelope, or already
                    // under the new key. Either way, don't touch it.
                    logger.Debug $"Rotation: scope={scopeId} key={key} unchanged ({reason})"
                    outcomes.Add(Unchanged(key, reason))
                | Ok plaintext ->
                    let envelope = seal newMasterKey scopeId key plaintext
                    let! result = inner.SetSecret(scopeId, key, envelope)

                    match result with
                    | Ok() ->
                        logger.Info $"Rotation: scope={scopeId} key={key} rotated"
                        outcomes.Add(Rotated key)
                    | Error msg ->
                        logger.Warn $"Rotation: scope={scopeId} key={key} failed ({msg})"
                        outcomes.Add(Failed(key, msg))

        return outcomes |> List.ofSeq
    }

/// Summarise a list of rotation outcomes into counts. Useful for
/// operator scripts to decide whether a rotation run met expectations.
let summariseRotation (outcomes: RotationOutcome list) =
    let rotated =
        outcomes
        |> List.sumBy (function
            | Rotated _ -> 1
            | _ -> 0)

    let unchanged =
        outcomes
        |> List.sumBy (function
            | Unchanged _ -> 1
            | _ -> 0)

    let failed =
        outcomes
        |> List.sumBy (function
            | Failed _ -> 1
            | _ -> 0)

    {|
        Rotated = rotated
        Unchanged = unchanged
        Failed = failed
        Total = outcomes.Length
    |}