// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

/// The blob-backed default `ISessionRegistry`. The session-id derivation
/// every caller shares is `SessionIdentity`.
///
/// One JSON blob per session at
/// `_platform/sessions/{scopeId}/{sessionId}.json`, over the composed
/// `IBlobStorage`. BCL-only JSON through `FableConverters` (GP 1) — no
/// vendor dependency, and the same converter set the wire uses, so a
/// `SessionRecord` read back off a blob is byte-equivalent to one that
/// crossed the wire.
///
/// Distributed-readiness: **distributed-ready** for the store itself —
/// every method reads and writes blobs and carries no state between
/// calls (GP 12 rule 4), so any instance answers identically. The
/// caller-side cache in `SessionRevocationMiddleware` is what is
/// per-instance; see the multi-instance caveat on `ISessionRegistry`.
module ToolUp.Platform.Scope.SessionRegistry

open System
open ToolUp.Platform
open ToolUp.Platform.BlobStorage
open ToolUp.Platform.Config
open ToolUp.Platform.Infra

/// The reserved platform container every `_platform/...` artefact lives
/// in. Matches `AuditReplicator` / `ConfigValidator`.
[<Literal>]
let Container = ScopeKey.PlatformContainer

[<Literal>]
let private Prefix = "sessions/"

// ─── Blob addressing ─────────────────────────────────────────────────

/// Validate a scope id destined to become a blob-key segment, reusing
/// the wave-wide `IdentitySanitiser` policy the team / permission /
/// share-token seams apply. A traversal scope id would otherwise let a
/// read enumerate — or a write land at — a chosen `_platform/...` path.
let private sanitiseScope (scopeId: string) : Result<string, SessionError> =
    match Auth.IdentitySanitiser.sanitiseScopeId scopeId with
    | Ok value -> Ok value
    | Error reason -> Error(SessionError.AccessDenied(sprintf "scopeId failed identity validation: %s" reason))

/// Session ids are derived SHA-256 hex (see `SessionIdentity`), so they
/// are structurally path-safe. This check exists anyway because the id
/// arrives from the WIRE on the revoke path, where a caller can send
/// whatever they like — and a 64-char-hex assertion is cheaper and more
/// exact than re-running the general sanitiser.
let private isDerivedId (sessionId: string) : bool =
    sessionId.Length = 64
    && sessionId
       |> Seq.forall (fun c -> (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f'))

let private scopePrefix (scopeId: string) = Prefix + scopeId + "/"

let private blobName (scopeId: string) (sessionId: string) =
    scopePrefix scopeId + sessionId + ".json"

// ─── Blob-backed implementation ──────────────────────────────────────

/// The blob-backed default. `retentionDays` bounds how long a record is
/// returned by `ListForUser` after `LastSeenAt` — an expired record is
/// filtered on read rather than swept, so there is no background service
/// to compose and no cost when the registry is unused (GP 13).
///
/// `now` is injected so the retention and revocation timestamps are
/// testable without a wall clock (the estate's frozen-now convention).
type BlobBackedSessionRegistry
    (blobs: IBlobStorage, logger: ILogger option, retentionDays: int, now: unit -> DateTimeOffset) =

    let warn (msg: string) =
        match logger with
        | Some l -> l.Warn msg
        | None -> ()

    let docs =
        BlobDocumentStore<SessionRecord>(
            blobs,
            BlobCodec.json<SessionRecord>,
            defaultArg logger (ConsoleLogger.ConsoleLogger() :> ILogger)
        )

    let path (scopeId: string) (sessionId: string) =
        DocPath.ofString (blobName scopeId sessionId)

    let unavailable (e: BlobMapStoreError) =
        SessionError.StoreUnavailable(BlobMapStoreError.describe e)

    /// The stored record, `None` when there is none, `Error` when it cannot
    /// be read or decoded — never `None` for that, because `Record` writes
    /// over a `None`, and a revoked session read as absent would be
    /// un-revoked by the next sign-in.
    let read (scopeId: string) (sessionId: string) : Async<Result<SessionRecord option, SessionError>> = async {
        let! loaded = docs.Read(ScopeKey.platform, path scopeId sessionId)
        return loaded |> Result.mapError unavailable
    }

    let write (record: SessionRecord) (scopeId: string) : Async<Result<unit, SessionError>> = async {
        let! written =
            docs.Update(ScopeKey.platform, path scopeId record.SessionId, (fun _ -> BlobUpdate.Write(record, ())))

        return written |> Result.mapError unavailable
    }

    /// Every record under one scope's prefix, bounded-parallel — `ListForUser`
    /// runs on an interactive page load. A record that will not read or
    /// decode is skipped with a warning (quarantined by the store): the list
    /// is a view, and the authority-bearing paths read the record itself.
    let readScope (scopeId: string) : Async<SessionRecord list> = async {
        let! rows = docs.List(ScopeKey.platform, scopePrefix scopeId, BlobDocumentStoreLimits.DefaultListDegree)

        return
            rows
            |> List.choose (fun (docPath, row) ->
                match row with
                | Ok record -> Some record
                | Error e ->
                    warn (
                        sprintf
                            "SessionRegistry: session record %s skipped: %s"
                            (DocPath.value docPath)
                            (BlobMapStoreError.describe e)
                    )

                    None)
    }

    let isExpired (at: DateTimeOffset) (record: SessionRecord) =
        retentionDays > 0 && record.LastSeenAt.AddDays(float retentionDays) < at

    interface ISessionRegistry with

        member _.Record(record) = async {
            match sanitiseScope record.ScopeId with
            | Error e -> return Error e
            | Ok scopeId ->
                if not (isDerivedId record.SessionId) then
                    return Error(SessionError.AccessDenied "sessionId is not a derived session identifier")
                else
                    match! read scopeId record.SessionId with
                    | Error e -> return Error e
                    // Already recorded. Return the STORED record, not the
                    // incoming one: `CreatedAt` and any revocation on the
                    // stored copy are the facts, and letting a returning
                    // credential overwrite them would both reset "signed
                    // in since" and un-revoke a revoked session.
                    | Ok(Some existing) -> return Ok existing
                    | Ok None ->
                        match! write record scopeId with
                        | Ok() -> return Ok record
                        | Error e -> return Error e
        }

        member _.Touch(scopeId, sessionId, seenAt) = async {
            match sanitiseScope scopeId with
            // A touch is a liveness signal, not an assertion (see the
            // interface doc): every miss is `Ok ()` rather than an error,
            // because there is nothing here worth failing the request
            // that carried it over.
            | Error _ -> return Ok()
            | Ok scope ->
                if not (isDerivedId sessionId) then
                    return Ok()
                else
                    match! read scope sessionId with
                    | Error e ->
                        warn (sprintf "SessionRegistry: touch skipped, the record could not be read. %A" e)
                        return Ok()
                    | Ok None -> return Ok()
                    | Ok(Some record) when not (SessionRecord.isActive record) -> return Ok()
                    | Ok(Some record) ->
                        // Minute-grain precision (GP 12 rule 6): a touch
                        // whose delta is under a minute is skipped, so a
                        // burst of requests on one session costs one blob
                        // write rather than one per request. Callers are
                        // told not to read `LastSeenAt` as a
                        // request-accurate clock precisely so this is
                        // conformant rather than a corner cut.
                        if seenAt - record.LastSeenAt < TimeSpan.FromMinutes 1.0 then
                            return Ok()
                        else
                            let! written = write { record with LastSeenAt = seenAt } scope

                            match written with
                            | Ok() -> return Ok()
                            | Error e ->
                                // A failed touch must not fail the request
                                // either — it costs a stale `LastSeenAt`,
                                // nothing more.
                                warn (sprintf "SessionRegistry: touch write failed; LastSeenAt is stale. %A" e)
                                return Ok()
        }

        member _.ListForUser(scopeId, userId) = async {
            match sanitiseScope scopeId with
            | Error e -> return Error e
            | Ok scope ->
                let at = now ()

                let! records = readScope scope

                return
                    records
                    |> List.filter (fun r -> r.UserId = userId.Value && not (isExpired at r))
                    |> Ok
        }

        member _.Revoke(scopeId, sessionId, actorUserId) = async {
            match sanitiseScope scopeId with
            | Error e -> return Error e
            | Ok scope ->
                if not (isDerivedId sessionId) then
                    return Error(SessionError.NotFound sessionId)
                else
                    match! read scope sessionId with
                    | Error e -> return Error e
                    | Ok None -> return Error(SessionError.NotFound sessionId)
                    | Ok(Some record) ->
                        // Idempotent: `SessionRecord.revoke` keeps the
                        // original revocation's timestamp and actor, so a
                        // repeat call is a no-op write rather than a
                        // rewriting of history.
                        let revoked = SessionRecord.revoke (now ()) actorUserId.Value record
                        return! write revoked scope
        }

        member this.RevokeAllForUser(scopeId, userId, actorUserId) = async {
            match sanitiseScope scopeId with
            | Error e -> return Error e
            | Ok scope ->
                let! records = readScope scope

                let active =
                    records
                    |> List.filter (fun r -> r.UserId = userId.Value && SessionRecord.isActive r)

                let at = now ()

                let! results =
                    active
                    |> List.map (fun r -> write (SessionRecord.revoke at actorUserId.Value r) scope)
                    |> fun xs -> Async.Parallel(xs, 16)

                // Count what actually landed, not what was attempted: the
                // caller reports this number to a user who is about to
                // decide whether they are safe, so an optimistic count is
                // worse than a small one.
                let revoked = results |> Array.filter Result.isOk |> Array.length

                match
                    results
                    |> Array.tryPick (function
                        | Error e -> Some e
                        | Ok() -> None)
                with
                | Some e when revoked = 0 -> return Error e
                | Some e ->
                    warn (sprintf "SessionRegistry: partial sign-out-everywhere for a user; some writes failed: %A" e)
                    return Ok revoked
                | None -> return Ok revoked
        }

        member _.IsRevoked(scopeId, sessionId) = async {
            // Fails open by construction — every non-affirmative path
            // returns `false`. See the interface doc for why: this is a
            // revocation list consulted AFTER the credential has been
            // validated, so failing closed would convert a store outage
            // into a fleet-wide sign-out.
            match sanitiseScope scopeId with
            | Error _ -> return false
            | Ok scope ->
                if not (isDerivedId sessionId) then
                    return false
                else
                    match! read scope sessionId with
                    | Ok(Some record) -> return not (SessionRecord.isActive record)
                    | Ok None
                    | Error _ -> return false
        }

module BlobBackedSessionRegistry =
    /// Build the blob-backed registry with the system clock. The
    /// four-argument constructor stays available for tests that need a
    /// frozen clock.
    let create (blobs: IBlobStorage) (logger: ILogger option) (retentionDays: int) : ISessionRegistry =
        BlobBackedSessionRegistry(blobs, logger, retentionDays, fun () -> DateTimeOffset.UtcNow) :> ISessionRegistry