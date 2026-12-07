// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

/// Derivation of the session id from the credential a request already
/// carries. **No new client-visible credential is minted anywhere in
/// this module** — the id is a one-way hash, so listing it back to a
/// user or accepting it in a revoke call grants nothing.
///
/// Why a derivation rather than a stored, server-generated id: a stored
/// id needs a lookup keyed by *something* on the request, and the only
/// candidates are the credential itself (so: derive) or a second cookie
/// (so: mint a new credential, which the phase explicitly forbids —
/// every additional bearer-shaped value is another thing to steal). A
/// derivation is also stateless across instances and survives a store
/// wipe: the same credential derives the same id on every node, forever,
/// with nothing to synchronise.
///
/// Pure: it holds no state and reads no store, so it compiles ahead of
/// the auth providers that stamp what they accept (`accept`) and of the
/// blob-backed registry (`SessionRegistry`) that records the sessions.
[<RequireQualifiedAccess>]
module ToolUp.Platform.Scope.SessionIdentity

open System
open System.Security.Cryptography
open System.Text
open System.Text.Json
open ToolUp.Platform


/// Domain separation for the hash. Any change here invalidates every
/// stored session id — an intentional, breaking act.
[<Literal>]
let private Purpose = "ToolUp.SessionRegistry.v1"

let private sha256Hex (material: string) : string =
    use h = SHA256.Create()

    h.ComputeHash(Encoding.UTF8.GetBytes material)
    |> Array.map _.ToString("x2")
    |> String.concat ""

/// Recover a JWT's `jti` claim without validating the token: the
/// provider that accepted the credential has already validated it, and
/// re-validating here would be a second, weaker implementation of its
/// job. The claim is read for STABILITY: a `jti` is the token's own
/// identity, so a re-issued token derives a different session (a
/// different sign-in) while the same token derives the same one.
let private jtiOf (token: string) : string option =
    match token.Split '.' with
    | [| _; payload; _ |] ->
        match Base64Url.tryDecode payload with
        | None -> None
        | Some bytes ->
            try
                use doc = JsonDocument.Parse(ReadOnlyMemory bytes)

                match doc.RootElement.TryGetProperty "jti" with
                | true, el when el.ValueKind = JsonValueKind.String ->
                    match el.GetString() with
                    | null
                    | "" -> None
                    | jti -> Some jti
                | _ -> None
            with _ ->
                None
    | _ -> None

/// The identity of a raw credential: `jti:<jti>` for a JWT carrying one,
/// else `raw:<SHA-256 hex>`. Never the credential itself.
let identityOf (credential: string) : string =
    match jtiOf credential with
    | Some jti -> "jti:" + jti
    | None -> "raw:" + sha256Hex credential

/// What an `IAuthProvider` stamps once it has validated `credential`,
/// carried by `carrier`: `AcceptedCredential.stamp items (accept carrier
/// credential)`. The credential is hashed here and discarded.
let accept (carrier: Auth.CredentialCarrier) (credential: string) : Auth.AcceptedCredential = {
    Identity = identityOf credential
    Carrier = carrier
}

/// Derive the session id for an authenticated caller from the identity
/// of the credential its provider accepted (`AcceptedCredential.Identity`:
/// the token's `jti`, or a SHA-256 of the raw value). A re-issued token
/// derives a different session (a different sign-in); the same token
/// derives the same one, whether it arrived in a header or a cookie.
let ofAcceptedIdentity (userId: string) (identity: string) : string =
    sha256Hex (Purpose + "|" + userId + "|" + identity)

/// Derive the session id for an authenticated caller from a raw
/// credential. It is hashed and immediately discarded: nothing in the
/// returned value, the stored record, or the audit row can be walked
/// back to it.
let ofCredential (userId: string) (credential: string) : string =
    ofAcceptedIdentity userId (identityOf credential)

/// Derive the session id for a sealed anonymous session.
///
/// `sessionId` here is the id recovered from the DataProtection-
/// sealed binding cookie — i.e. server-issued and verified before it
/// reaches this function. Hashing it anyway is not ceremony: the
/// sealed id IS the anonymous storage-scope id and rides `X-User-Id`
/// in plaintext, so using it verbatim as the registry key would make
/// a session record addressable by a value any observer of the
/// request has seen. The hash is the same one-way step the
/// authenticated path takes, which also keeps both kinds of session
/// id indistinguishable in shape.
let ofAnonymousSession (sessionId: string) : string =
    sha256Hex (Purpose + "|anonymous|" + sessionId)

/// Derive the session id for a resolved `Subject` and, where the
/// subject is authenticated, the identity of the credential its provider
/// accepted (`AcceptedCredential.Identity`). `None` when nothing stable
/// is available to derive from — an authenticated request whose provider
/// stamped no credential (a header-auth deployment, say) has no
/// per-session identity to record, and inventing one per request would
/// fill the store with single-use rows nobody can act on.
///
/// `ClaimBearer` is deliberately `None`: a share-token claim already
/// has its own revocation path (`IShareTokenStore.Revoke`), and
/// recording it here would create a second, divergent place to
/// revoke the same thing. A publication reader's sign-in is a session
/// like a member's, recorded so it can be listed and revoked.
let private ofSubjectIdentity (subject: Subject) (identity: string option) : string option =
    match subject, identity with
    | AnonymousSession sid, _ when sid <> "" -> Some(ofAnonymousSession sid)
    | AnonymousSession _, _ -> None
    | Subject.AuthenticatedUser userId, Some id
    | TeamMember(userId, _), Some id
    | Subject.PublicationReader userId, Some id when id <> "" -> Some(ofAcceptedIdentity userId id)
    | Subject.AuthenticatedUser _, _
    | TeamMember _, _
    | Subject.PublicationReader _, _
    | Subject.ClaimBearer _, _ -> None

/// The session id for `subject` and the credential its provider stamped
/// on the request (`AcceptedCredential.ofItems`) — what
/// `SessionRevocationMiddleware` derives every session from.
let ofAccepted (subject: Subject) (accepted: Auth.AcceptedCredential option) : string option =
    ofSubjectIdentity subject (accepted |> Option.map _.Identity)

/// The session id for `subject` and a raw presented credential.
let ofSubject (subject: Subject) (credential: string option) : string option =
    ofSubjectIdentity subject (credential |> Option.filter (fun c -> c <> "") |> Option.map identityOf)