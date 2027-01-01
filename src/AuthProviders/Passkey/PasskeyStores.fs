// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.AuthProviders.Passkey.PasskeyStores

open System
open System.Collections.Generic
open System.Security.Cryptography
open System.Text.Json
open ToolUp.Platform
open ToolUp.Platform.BlobStorage
open ToolUp.Platform.Secrets
open ToolUp.AuthProviders.Passkey.PasskeyTypes
open ToolUp.Platform.Jobs

// ─── Challenge store — short-TTL, single-use ─────────────────────────
//
// A begin-ceremony issues a random challenge; the matching complete
// call must present it before it expires and it is consumed on first
// take (single-use — replay defence). The pending record also carries
// the exact Fido2 options object the verifier needs as `OriginalOptions`
// plus the resolved identity, so the complete leg is stateless w.r.t.
// the browser payload.
//
// **Distributed-readiness: dev/single-instance by default.** The
// default `InMemoryPasskeyChallengeStore` holds challenges in-process,
// so a multi-instance deployment behind a round-robin balancer must run
// sticky sessions for the ~2-minute ceremony window, or supply a shared
// `IPasskeyChallengeStore`. Documented in the companion README; the
// interface exists precisely so a Redis-backed store can drop in.

/// One in-flight ceremony challenge. `Options` is the boxed Fido2
/// options object (`CredentialCreateOptions` for registration,
/// `AssertionOptions` for assertion) fed back to the verifier as
/// `OriginalOptions`.
type PendingChallenge = {
    Kind: ChallengeKind
    Options: obj
    UserId: UserId option
    UserHandle: string option
    DisplayName: string option
    Email: string option
    Username: string option
    /// The registration grant ground (`ExistingSession` / `Bootstrap`
    /// / `PendingInvite` / `OpenRegistration`) carried to the complete
    /// leg, which admits the enrolment on it. `None` for assertion challenges.
    Grant: string option
    /// The invitation link token a `PendingInvite` registration redeems at
    /// the complete leg. Held server-side only; `None` on every other grant.
    InviteToken: string option
    ExpiresAt: DateTime
}

/// Pluggable challenge store. Identity by value (`challengeId : string`),
/// async-free by design (the operation is a memory / cache poke, not an
/// I/O boundary — a distributed impl wraps its own client). Single-use
/// take.
type IPasskeyChallengeStore =
    /// Store a pending challenge under `challengeId`. Overwrites silently
    /// (challenge ids are random and unique in practice).
    abstract Put: challengeId: string * challenge: PendingChallenge -> unit
    /// Atomically remove and return the challenge if present AND not
    /// expired. Returns `None` for a missing, already-consumed, or
    /// expired challenge — all indistinguishable to the caller.
    abstract TryTake: challengeId: string -> PendingChallenge option

/// How many ceremonies may be in flight at once in one process. Beginning a
/// ceremony needs no credentials, so this is what bounds how many an anonymous
/// flood can have the process hold.
let private maxPendingChallenges = 16384

/// In-memory single-instance default. Holds a fixed number of challenges: at
/// the limit the oldest makes room for the newest, so a flood costs the
/// ceremonies that have waited longest and never the process. Every operation
/// takes constant time (amortised over the expired challenges a `Put` drops).
type InMemoryPasskeyChallengeStore() =
    let gate = obj ()
    // Oldest first. `byId` holds each challenge's place in `order`, so a
    // challenge that is taken or replaced gives its place up at once.
    let order = LinkedList<struct (string * PendingChallenge)>()

    let byId = Dictionary<string, LinkedListNode<struct (string * PendingChallenge)>>()

    let remove (node: LinkedListNode<struct (string * PendingChallenge)>) =
        let struct (id, _) = node.Value
        order.Remove node
        byId.Remove id |> ignore

    let isExpired (node: LinkedListNode<struct (string * PendingChallenge)>) =
        let struct (_, challenge) = node.Value
        challenge.ExpiresAt < DateTime.UtcNow

    interface IPasskeyChallengeStore with
        member _.Put(challengeId, challenge) =
            lock gate (fun () ->
                match byId.TryGetValue challengeId with
                | true, replaced -> remove replaced
                | _ -> ()

                while order.Count > 0 && isExpired order.First do
                    remove order.First

                if order.Count >= maxPendingChallenges then
                    remove order.First

                byId[challengeId] <- order.AddLast(struct (challengeId, challenge)))

        member _.TryTake(challengeId) =
            lock gate (fun () ->
                match byId.TryGetValue challengeId with
                | true, node ->
                    remove node

                    if isExpired node then
                        None
                    else
                        let struct (_, challenge) = node.Value
                        Some challenge
                | _ -> None)

// ─── Credential store — blob-backed, `_platform` scope ───────────────
//
// One blob per credential at
// `_platform/auth/passkeys/{credentialIdB64Url}.json`. The credential
// id (base64url) is a blob-safe name segment (URL-safe alphabet, no
// path separators).
//
// A user's credentials are found through an index: one blob per credential
// at `_platform/auth/passkey-users/{userHandle}/{credentialIdB64Url}.json`,
// read by listing the user's prefix. One blob each, rather than one list per
// user, so two enrolments never write the same blob. The name carries the
// whole entry.
//
// The index decides whether an id is free to enrol, so an entry too many is
// harmless (the credential it names is absent, and is skipped) and an entry
// missing is not: it would hand a user's id to the next caller who asks for
// it. Every write below is ordered to fail in the first direction.

/// Prefix of the per-user index. Outside `CredentialBlobPrefix`, so a
/// credential listing never reads it.
let private userIndexPrefix = "auth/passkey-users/"

/// Marks the index complete: every credential stored before the index existed
/// has its entry. Deleting this blob makes the next lookup index the whole
/// store again.
let private userIndexCompleteBlob = "auth/passkey-users-complete.json"

let private jsonOptions: JsonSerializerOptions =
    // The F#-aware STJ converter set (Option / list / record) — the SDK
    // wire-format serializer, shared with the audit-sink companions. A
    // plain `JsonSerializerOptions()` would mangle `Email: string option`
    // and `Transports: string list`.
    ToolUp.Remoting.Json.SystemTextJson.PlatformJson.options

/// SHA-256 of the platform UserId, base64url-encoded — the stable,
/// non-PII WebAuthn user handle. Deterministic so every credential a
/// user enrols shares one handle and the assertion path can tie a
/// resolved credential back to its owner.
let userHandleFor (userId: string) : string =
    use sha = SHA256.Create()
    Base64Url.encode (sha.ComputeHash(System.Text.Encoding.UTF8.GetBytes userId))

/// Blob-backed passkey credential persistence.
type PasskeyCredentialStore(blobs: IBlobStorage) =
    let container = PasskeyConfig.PlatformContainer

    let blobName (credentialIdB64Url: string) =
        PasskeyConfig.CredentialBlobPrefix + credentialIdB64Url + ".json"

    let userPrefix (userId: string) =
        userIndexPrefix + userHandleFor userId + "/"

    /// The record a credential blob holds; `None` for content that is not one,
    /// which an erased credential's tombstone is.
    let parse (bytes: byte[]) : PasskeyCredentialRecord option =
        try
            let json = System.Text.Encoding.UTF8.GetString bytes
            Some(JsonSerializer.Deserialize<PasskeyCredentialRecord>(json, jsonOptions))
        with _ ->
            None

    /// The record in the credential blob `name`, `Ok None` when there is none,
    /// and `Error` when there is a blob the store could not read. It is the
    /// listing that tells the last two apart: a cloud store that cannot be
    /// reached answers `Exists` with `false`, and raises from `List`.
    let read (name: string) : Async<Result<PasskeyCredentialRecord option, string>> = async {
        match! blobs.Download(container, name) with
        | Ok bytes -> return Ok(parse bytes)
        | Error e ->
            let! present = blobs.List(container, name)
            return if present.IsEmpty then Ok None else Error e
    }

    /// Every stored credential, and whether all of them could be read.
    let scan () : Async<PasskeyCredentialRecord list * bool> = async {
        let! names = blobs.List(container, PasskeyConfig.CredentialBlobPrefix)
        let! reads = names |> List.map read |> Async.Parallel

        let records =
            reads |> Array.choose (Result.toOption >> Option.flatten) |> Array.toList

        return records, reads |> Array.forall Result.isOk
    }

    let indexEntry (record: PasskeyCredentialRecord) =
        userPrefix record.UserId.Value + record.CredentialId + ".json"

    let index (record: PasskeyCredentialRecord) : Async<Result<unit, string>> = async {
        let! written = blobs.Upload(container, indexEntry record, "{}"B)
        return written |> Result.map ignore
    }

    /// Index every credential already stored, and return them. The index is
    /// marked complete only when every credential was read and every entry
    /// written; otherwise, or when the mark itself is refused, the next lookup
    /// does this again.
    let indexAll () : Async<PasskeyCredentialRecord list> = async {
        let! records, readAll = scan ()
        let! written = Async.Parallel(records |> List.map index, maxDegreeOfParallelism = 16)

        if readAll && written |> Array.forall Result.isOk then
            let! _ = blobs.Upload(container, userIndexCompleteBlob, "{}"B) // best-effort-write: unmarked, the next lookup indexes the store again
            ()

        return records
    }

    /// Persist (or overwrite) a credential record. Its index entry is written
    /// first, so no credential is ever stored that a lookup by user misses.
    member _.Save(record: PasskeyCredentialRecord) : Async<Result<unit, string>> = async {
        match! index record with
        | Error e -> return Error e
        | Ok() ->
            let json = JsonSerializer.Serialize(record, jsonOptions)
            let bytes = System.Text.Encoding.UTF8.GetBytes json
            let! r = blobs.Upload(container, blobName record.CredentialId, bytes)
            return r |> Result.map ignore
    }

    /// Fetch a single credential by its base64url id.
    member _.TryGet(credentialIdB64Url: string) : Async<PasskeyCredentialRecord option> = async {
        match! blobs.Download(container, blobName credentialIdB64Url) with
        | Ok bytes -> return parse bytes
        | Error _ -> return None
    }

    /// True when a credential with this id is stored — what the
    /// `IsCredentialIdUniqueToUser` guard asks.
    member _.Exists(credentialIdB64Url: string) : Async<bool> =
        blobs.Exists(container, blobName credentialIdB64Url)

    /// Every stored credential. Reads the whole store; to find one user's,
    /// use `ListByUserId`.
    member _.ListAll() : Async<PasskeyCredentialRecord list> = async {
        let! records, _ = scan ()
        return records
    }

    /// Credentials enrolled by one platform identity, found through the
    /// per-user index. Raises when one of them is stored but cannot be read:
    /// the caller must not take a user who holds a passkey for one who does
    /// not. The first call over a store written before the index existed
    /// reads every credential, once, to build it.
    member _.ListByUserId(userId: string) : Async<PasskeyCredentialRecord list> = async {
        let! candidates = async {
            match! blobs.Exists(container, userIndexCompleteBlob) with
            | false -> return! indexAll ()
            | true ->
                let prefix = userPrefix userId
                let! entries = blobs.List(container, prefix)

                let! reads =
                    entries
                    |> List.map (fun entry -> read (PasskeyConfig.CredentialBlobPrefix + entry.Substring prefix.Length))
                    |> Async.Parallel

                return [
                    for outcome in reads do
                        match outcome with
                        | Ok(Some record) -> record
                        | Ok None -> ()
                        | Error e ->
                            raise (InvalidOperationException $"a passkey of this user is stored but unreadable: {e}")
                ]
        }

        return candidates |> List.filter (fun r -> r.UserId = UserId userId)
    }

    /// Delete a credential (idempotent), then its index entry. When only the
    /// entry could not be deleted the `Error` names it: the credential is gone
    /// and the entry left behind is skipped by every lookup.
    member this.Remove(credentialIdB64Url: string) : Async<Result<unit, string>> = async {
        let! stored = this.TryGet credentialIdB64Url

        match! blobs.Delete(container, blobName credentialIdB64Url) with
        | Error e -> return Error e
        | Ok() ->
            match stored with
            | None -> return Ok()
            | Some record ->
                let entry = indexEntry record

                match! blobs.Delete(container, entry) with
                | Ok() -> return Ok()
                | Error e ->
                    return
                        Error
                            $"the passkey is revoked, but its index entry {container}/{entry} could not be deleted: {e}"
    }

    /// Write `blobName` only if it does not exist yet. Exactly one of any
    /// number of racing writers, on one replica or many, gets `Ok true`; the
    /// rest get `Ok false`. A store without conditional writes cannot make
    /// that promise, so it refuses rather than guessing.
    member private _.CreateOnly(blobName: string, userId: UserId) : Async<Result<bool, string>> = async {
        match ConditionalBlobStorage.tryOf blobs with
        | Some cas ->
            let marker =
                JsonSerializer.Serialize(
                    {|
                        UserId = userId.Value
                        At = DateTime.UtcNow
                    |}
                )

            match! cas.UploadWithETag(container, blobName, System.Text.Encoding.UTF8.GetBytes marker, IfAbsent) with
            | Ok _ -> return Ok true
            | Error(ETagMismatch _) -> return Ok false
            | Error(ConditionalWriteFailure message) -> return Error message
        | None ->
            return
                Error
                    "passkey enrolment needs a blob store with conditional writes (IConditionalBlobStorage), so that a one-time grant is spent exactly once across replicas"
    }

    /// Whether the bootstrap token has been spent: its marker blob exists
    /// in the store every replica's credentials live in.
    member _.IsBootstrapConsumed() : Async<bool> =
        blobs.Exists(container, PasskeyConfig.BootstrapMarkerBlob)

    /// Spend the bootstrap token for `userId`, create-only: of two
    /// ceremonies racing it, exactly one wins and the other is refused.
    member this.ConsumeBootstrap(userId: UserId) : Async<Result<unit, string>> = async {
        match! this.CreateOnly(PasskeyConfig.BootstrapMarkerBlob, userId) with
        | Ok true -> return Ok()
        | Ok false -> return Error "The bootstrap token has already been used."
        | Error e -> return Error $"The bootstrap token could not be consumed: {e}"
    }

    /// Claim a new user id for one enrolment, create-only, so two ceremonies
    /// racing to enrol the same new id cannot both succeed.
    member this.ClaimIdentity(userId: UserId) : Async<Result<unit, string>> = async {
        match! this.CreateOnly(PasskeyConfig.IdentityClaimPrefix + userHandleFor userId.Value + ".json", userId) with
        | Ok true -> return Ok()
        | Ok false -> return Error "That username has just been taken; choose another."
        | Error e -> return Error $"The username could not be claimed: {e}"
    }

    /// Release a claim whose enrolment was refused after it was taken.
    /// `Error` when the store could not delete the claim: the username stays
    /// unenrollable until the claim blob the message names is removed.
    member _.ReleaseIdentity(userId: UserId) : Async<Result<unit, string>> = async {
        let claim = PasskeyConfig.IdentityClaimPrefix + userHandleFor userId.Value + ".json"

        match! blobs.Delete(container, claim) with
        | Ok() -> return Ok()
        | Error e -> return Error $"the identity claim {container}/{claim} could not be released: {e}"
    }

// ─── Session signing secret ──────────────────────────────────────────

/// Resolve the HS256 session signing secret from `ISecretStore` under
/// `_platform`, auto-generating a 32-byte random secret on first use
/// (mirrors `ShareTokenStore`'s key bootstrap). Re-reads after a
/// generate so concurrent first-callers converge on whichever write
/// landed — a token minted under a superseded secret would otherwise
/// fail validation.
///
/// Phase 1105 — a generated secret the store REFUSED is never served.
/// Callers cache the resolved secret for the life of the process, so a
/// refused write would have signed every session with a key no other
/// instance (and no restart) holds. When the write is refused and the
/// re-read finds no secret a concurrent caller persisted, this raises:
/// the signature has no failure channel, and the raise is the honest
/// answer — the next request resolves again.
let resolveSigningSecret (secrets: ISecretStore) : Async<string> = async {
    match! secrets.GetSecret(PasskeyConfig.PlatformContainer, PasskeyConfig.SigningKeySecretName) with
    | Some s when s <> "" -> return s
    | _ ->
        let generated = Convert.ToBase64String(RandomNumberGenerator.GetBytes 32)

        let! written = secrets.SetSecret(PasskeyConfig.PlatformContainer, PasskeyConfig.SigningKeySecretName, generated)

        match! secrets.GetSecret(PasskeyConfig.PlatformContainer, PasskeyConfig.SigningKeySecretName) with
        | Some s when s <> "" -> return s
        | _ ->
            match written with
            | Ok() -> return generated
            | Error e ->
                return
                    raise (
                        InvalidOperationException(
                            sprintf
                                "passkey session signing secret '%s' could not be persisted in '%s' (%s); no session is signed with an unpersisted key"
                                PasskeyConfig.SigningKeySecretName
                                PasskeyConfig.PlatformContainer
                                e
                        )
                    )
}