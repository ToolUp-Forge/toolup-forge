// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.Platform.BlobStorage

open System

/// Summary metadata for a blob. Returned by `GetMetadata` so callers can
/// make cache / freshness / size decisions without downloading the
/// content. Providers populate all fields where the backing store
/// exposes them; `ContentType` is `None` when the store does not track
/// it (e.g. local filesystem, which infers from extension at download
/// time only).
type BlobMetadata = {
    /// Size of the blob in bytes.
    Size: int64
    /// Last modification time in UTC. For append-only stores, the time
    /// the blob was written.
    LastModified: DateTime
    /// MIME type when the backing store tracks it; `None` otherwise.
    ContentType: string option
}

/// Why a compose-from-parts did not produce an object.
/// Two answers, and they are not interchangeable:
///
///   * `NotSupported` — this implementation has no bounded-memory
///     multi-part commit primitive (or, like the whole-blob encryption
///     decorator, cannot have one). Advisory: the caller falls back to
///     materialised assembly and the object is still produced. This is
///     the answer `CanComposeFrom = false` promises, and it must be
///     reachable without side effects.
///   * `ComposeFailed` — a compose was attempted and failed
///     operationally. The caller SURFACES this rather than falling
///     back: retrying the whole object through memory after the store
///     has already begun a multi-part commit is how a deployment that
///     deliberately sized its heap for O(chunk) discovers it did not.
///
/// Qualified access — `NotSupported` is a common word.
[<RequireQualifiedAccess>]
type ComposeRefusal =
    /// This implementation cannot compose server-side. `reason` is a
    /// diagnostic for logs and preflight advisories, never shown to an
    /// end user.
    | NotSupported of reason: string
    /// The compose was attempted and failed. Callers surface this
    /// rather than falling back.
    | ComposeFailed of message: string

/// Abstraction for blob/object storage.
/// Implementations may target Azure Blob Storage, AWS S3, GCS, or local filesystem.
///
/// **Scope discipline (non-negotiable).** Container names MUST be derived from a
/// resolved `StorageScope`, not from user input. Known scope prefixes:
///   - `user-{userId}` — individual user scope
///   - `team-{teamId}` — team scope
///   - `session-{sessionId}` — anonymous/ephemeral scope
///   - `_platform` — reserved SDK-level container (teams, memberships, permissions)
///
/// Callers that construct container names from any other source are bypassing team
/// isolation and will be rejected in code review. Implementations
/// SHOULD log or audit container names that do not match these prefixes so accidental
/// violations surface early.
///
/// **`ValidatedContainer` newtype — decision: not adopted (resolved 2026-05-15).**
/// We deferred, to the cloud-storage review, whether to make
/// `container` a newtype constructible only from a resolved `StorageScope` so the
/// invariant above is type-enforced rather than docstring-enforced. The
/// cloud-storage providers have shipped (Azure / S3 / GCS) and the call is: keep
/// `container: string`. Rationale:
///   1. The invariant is already enforced at its single source — the server-side
///      scope derivation (`ScopeKey` from the resolved subject) is the only place a scope container is minted;
///      user input never reaches it. A newtype would re-assert at ~70 call sites
///      a property that one chokepoint already guarantees.
///   2. Legitimate non-scope containers exist (`_platform`, audit-sink target
///      containers, health-probe containers). A "only from `StorageScope`"
///      constructor would need escape hatches for these, diluting the guarantee
///      it exists to provide.
///   3. The cloud-storage providers all treat `container` as an opaque
///      scope-derived prefix; none needed container-validation logic — the
///      runtime check buys little over the resolver-level invariant.
///   4. The contract tests already assert the scope-parameter property
///      across every implementation.
/// Net: the newtype is a breaking ripple through every caller and implementation
/// for a docstring-grade invariant already covered upstream and by contract tests
/// (added weight must justify itself). Revisit only if a future provider
/// cannot enforce isolation at the resolver boundary.
///
/// **Amended 2026-10-29: the `container` parameter stays a string BY
/// DESIGN — not as a deferral.** It is the portability boundary: every
/// implementation, first-party and companion, takes an opaque string, and the four
/// reasons above still hold of THIS parameter — one chokepoint mints containers,
/// legitimate non-scope containers exist, providers treat the name as opaque, and
/// the contract pack asserts the scope property on every backend. What the
/// 2026-05-15 decision did not weigh was the other direction: the grammar relating
/// a scope to its container was minted by interpolation in several places and
/// parsed back by prefix tests in several more. That is now carried by a type at
/// the layer that constructs keys — `ScopeKey` (`team` / `user` / `session` /
/// claim / the reserved `_platform` shard), whose `ScopeKey.container` is the one
/// function that produces a container string and `ScopeKey.tryParseContainer` the
/// one reader of names already at rest. Isolation (GP 4) therefore lives where the
/// key is built, and no `IBlobStorage` implementer moves (GP 12). Nothing further
/// is planned for this parameter at 1.0.
type IBlobStorage =
    /// Upload content to a blob. `container` must be a scope-derived name (see type docs).
    abstract Upload: container: string * blobName: string * content: byte[] -> Async<Result<string, string>>
    /// Download a blob's content. `container` must be a scope-derived name (see type docs).
    abstract Download: container: string * blobName: string -> Async<Result<byte[], string>>
    /// Delete a blob. `container` must be a scope-derived name (see type docs).
    /// Idempotent — deleting a non-existent blob returns `Ok`.
    abstract Delete: container: string * blobName: string -> Async<Result<unit, string>>
    /// List blobs in a container with optional prefix. `container` must be a scope-derived name (see type docs).
    abstract List: container: string * prefix: string -> Async<string list>
    /// Return whether a blob exists at the given path. Cheaper than
    /// `Download` when callers only need existence (cache-probe, idempotent
    /// upload checks, file-manager reload). `container` must be a
    /// scope-derived name (see type docs).
    abstract Exists: container: string * blobName: string -> Async<bool>
    /// Return summary metadata for a blob without downloading its content.
    /// `Error` when the blob does not exist or the backing store failed.
    /// `container` must be a scope-derived name (see type docs).
    abstract GetMetadata: container: string * blobName: string -> Async<Result<BlobMetadata, string>>

    /// Bounded ranged read. Download at most `length` bytes
    /// starting at byte `offset`, without materialising the rest of the
    /// blob (cloud implementations issue a native HTTP range request;
    /// the local implementation seeks). `container` must be a
    /// scope-derived name (see type docs).
    ///
    /// **Semantics (contract-tested across every implementation):**
    ///   - `offset < 0` or `length <= 0` → `Error` (invalid arguments).
    ///   - Missing blob → `Error` (parity with `Download`).
    ///   - **Fully past EOF** (`offset >= size`) → `Ok [||]` (past-EOF
    ///     clamp; providers' 416 responses map here, distinguished
    ///     from not-found).
    ///   - **Partial overlap** (`offset < size < offset + length`) →
    ///     `Ok` with the overlapping bytes ONLY — a result SHORTER
    ///     than `length`. Never an error, never zero-padded to
    ///     `length`, never a whole-blob read.
    ///   - Otherwise the bytes `[offset, min(offset + length, size))`;
    ///     concatenating consecutive ranges byte-equals the full
    ///     `Download`.
    ///
    /// The two clauses meet at `offset = size`, which is the FIRST
    /// fully-past offset and reads empty — the boundary an off-by-one
    /// lands on, so it is pinned by its own contract case.
    ///
    /// **Why past-EOF is `Ok [||]` and not an error (2026-08-27 —
    /// decided, not inherited).** Every real object store
    /// answers a fully-past range with HTTP **416 / range-not-
    /// satisfiable**; only a local seek returns nothing naturally. The
    /// seam nonetheless keeps `Ok [||]` and requires each
    /// implementation to NORMALISE. That is a promise implementations
    /// owe callers, not a description of what the vendors do, and it
    /// was weighed against following the clouds:
    ///
    ///   1. **Callers rely on it, and the deepest one fails SILENTLY
    ///      without it.** `IContentRangeReader.ReadContentRange` and
    ///      `IStreamingDatasetCodec.DecodeChunk` each re-state
    ///      "past-EOF → `Ok [||]`" as their own documented semantics,
    ///      and the streaming paging path treats ANY range-read error
    ///      as "streaming unavailable" and falls back to materialising
    ///      the whole blob. Turning end-of-stream into an error would
    ///      raise nothing — it would quietly abandon the bounded read
    ///      path this method exists to provide, on exactly the
    ///      multi-GB vintages it was cut for.
    ///   2. **There is no honest error to return.** The failure channel
    ///      here is `string`. A typed `RangeNotSatisfiable` outcome
    ///      would mean widening the return type of a Core public
    ///      surface across every implementation, decorator and
    ///      consumer, for a distinction no caller asked for.
    ///   3. **The normalisation demonstrably holds.** The first armed
    ///      cloud-parity run measured all three clouds red on this
    ///      case, which read as a cross-cloud contract disagreement.
    ///      It was not one: each companion already mapped 416 here and
    ///      the mapping was unreachable — see the implementer's note.
    ///
    /// **Partial overlap needs no normalisation** — S3, Azure Blob and
    /// GCS all clamp a range that starts inside the object and runs off
    /// the end, answering 206 with the overlapping bytes. It is only
    /// the fully-past case they refuse.
    ///
    /// **Implementer's note — the 416 catch must survive
    /// `AggregateException`.** `Async.AwaitTask` can surface a faulted
    /// task's `AggregateException` rather than the vendor exception
    /// inside it, so a `catch` that type-tests the vendor exception
    /// directly never fires and the 416 falls through to the catch-all
    /// as an `Error`. The defect is invisible against a local or
    /// in-memory store and reproduces only against a real backend,
    /// which is why it survived to the first armed parity run in all
    /// three companions at once. Unwrap before matching — match through
    /// the `ProviderException` pattern of `ToolUp.Platform.ProviderExceptions`
    /// (the in-tree cloud companions each carried a
    /// private copy before it), which an architecture-fitness test now
    /// requires of every module that awaits through `Async.AwaitTask`.
    ///
    /// **No open-ended range.** "Offset to EOF" is deliberately not
    /// expressible — callers combine `GetMetadata` (`Size`) with a
    /// capped-chunk loop, so no implementation is ever forced to
    /// materialise a whole object to satisfy a range. Portability
    /// audit (GP 12): identity by value (`byte[]`, not a stream —
    /// also what keeps retry decorators safe: a returned buffer can
    /// be re-fetched, a partially-consumed stream cannot), async at
    /// boundary, failure as `Result` data, stateless.
    ///
    /// Custom implementations without a native range primitive can
    /// delegate to `BlobStorage.downloadRangeViaDownload` (download-
    /// then-slice — correct, not cheap).
    ///
    /// **Encryption caveat:** the `EncryptedBlobStorage` decorator
    /// refuses ranged reads (whole-blob AES-GCM — a mid-blob
    /// ciphertext range is undecryptable); callers reading encrypted
    /// content use `Download`.
    abstract DownloadRange:
        container: string * blobName: string * offset: int64 * length: int -> Async<Result<byte[], string>>

    /// Does this implementation have a bounded-memory
    /// multi-part commit primitive? A cheap, side-effect-free
    /// declaration, read BEFORE any work is done, so a caller with an
    /// O(object) fallback never pays for a walk it is about to repeat.
    ///
    /// `true` promises that `ComposeFrom` will attempt a real compose —
    /// not that it will succeed. `false` promises the converse
    /// completely: `ComposeFrom` returns `NotSupported` and touches
    /// nothing.
    ///
    /// A property rather than probing `ComposeFrom` with an empty part
    /// list: a capability question answered by calling the operation is
    /// a capability question that can have side effects, and the one
    /// caller this exists for (media-library session commit) must decide
    /// which of two whole strategies to run before it reads a byte.
    abstract CanComposeFrom: bool

    /// Concatenate objects ALREADY IN THIS STORE into one
    /// target object, in the order given, without ever materialising the
    /// whole result. Returns the total byte length written.
    ///
    /// This is the seam that makes resumable-upload commit cost
    /// O(chunk) instead of O(object): the chunks a session accumulated
    /// are already blobs, so assembly is a compose over parts the store
    /// holds, not a download-concatenate-upload through the app's heap.
    ///
    /// **Semantics (contract-tested across every implementation):**
    ///   - `CanComposeFrom = false` → `Error (NotSupported …)`, always,
    ///     with no write attempted.
    ///   - An empty `sourceBlobNames` → `Error (ComposeFailed …)`. A
    ///     zero-part compose has no honest answer: writing an empty
    ///     object and returning `Ok 0L` would let a caller whose part
    ///     listing silently came back empty commit an empty object over
    ///     a real one.
    ///   - A missing source → `Error (ComposeFailed …)`; the target is
    ///     left as it was where the backend allows (a multi-part commit
    ///     is abandoned rather than completed).
    ///   - Otherwise the target holds the parts' bytes concatenated in
    ///     the given order, and `Ok n` where `n` is that total —
    ///     `Download`ing the target byte-equals concatenating the
    ///     parts' `Download`s.
    ///   - The target may be one of the sources' container but MUST NOT
    ///     be one of the sources; implementations are not required to
    ///     detect that, and the behaviour is undefined.
    ///
    /// **Memory (the whole point).** An implementation MUST NOT hold
    /// more than a bounded working set — one part, or a fixed
    /// coalescing buffer — regardless of the number of parts or the
    /// size of the result. An implementation that cannot honour that
    /// declares `CanComposeFrom = false` and refuses; it does not
    /// quietly buffer. `BlobStorage.composeFromViaDownload` exists for
    /// implementors who want correctness NOW and accept the O(object)
    /// cost knowingly — it is not the default, and a store that uses it
    /// still declares `CanComposeFrom = false` so the media library
    /// keeps taking the path it can reason about.
    ///
    /// **Scope isolation (GP 4).** `container` is scope-derived exactly
    /// as everywhere else on this interface; target and sources share
    /// it, so a compose can never cross scopes.
    ///
    /// **Encryption caveat:** the `EncryptedBlobStorage`
    /// decorator refuses (whole-blob AES-GCM — concatenated ciphertext
    /// envelopes are not the envelope of the concatenated plaintext),
    /// exactly as it refuses ranged reads. Encrypted deployments commit
    /// through the materialised path with the documented advisory.
    ///
    /// Portability audit (GP 12): identity by value (part NAMES and a
    /// byte count, no streams handed across the seam — so a retry
    /// decorator can re-run the call), async at boundary, failure as
    /// `Result` data, stateless, single-container.
    abstract ComposeFrom:
        container: string * targetBlobName: string * sourceBlobNames: string list ->
            Async<Result<int64, ComposeRefusal>>

    /// GDPR Article 17 erasure surface. Erase (or redact)
    /// every blob in `container` whose name starts with `prefix`,
    /// per `policy`:
    ///
    ///  - `HardDelete` — delete every matching blob.
    ///  - `Tombstone` / `RetainPerCompliance` — overwrite each
    ///    matching blob's content with `Erasure.TombstoneMarker`
    ///    while keeping its name. Blob bytes are opaque, so the
    ///    store cannot structurally redact individual fields — it
    ///    replaces the whole payload and keeps the key so the
    ///    erasure is discoverable. Both policies behave identically
    ///    here (raw blob storage is not the audit/event fabric, so
    ///    neither refuses).
    ///
    /// **Prefix-scoped.** The caller supplies the subject prefix;
    /// deployments that store per-subject blobs under a name prefixed
    /// by the subject id get them erased. A blank `prefix` is a
    /// zero-count no-op (it would otherwise match every blob in the
    /// container — a catastrophic over-erasure).
    ///
    /// **Scope isolation (GP 4).** `container` is scope-derived (see
    /// the type-level scope-discipline note); another scope's
    /// container is structurally unreachable.
    ///
    /// `dryRun = true` counts matching blobs without mutating.
    /// Default implementations delegate to `BlobStorage.eraseByPrefix`
    /// (List + Delete / Upload over this same interface). Portability
    /// audit (GP 12): identity by value, async at boundary, failure
    /// as `ErasureError`, stateless, single-container, precision
    /// declared above.
    abstract Erase:
        container: string * prefix: string * policy: ErasurePolicy * dryRun: bool ->
            Async<Result<ErasureSummary, ErasureError>>

/// Shared download-then-slice fallback for
/// `IBlobStorage.DownloadRange`. Correct against the contract semantics
/// but NOT cheap: it materialises the whole blob and slices. In-tree
/// test doubles and custom implementations without a native range
/// primitive delegate here; production implementations override with a
/// native seek / HTTP range request so bounded reads stay bounded.
let downloadRangeViaDownload
    (store: IBlobStorage)
    (container: string)
    (blobName: string)
    (offset: int64)
    (length: int)
    : Async<Result<byte[], string>> =
    async {
        if offset < 0L then
            return Error "DownloadRange: offset must be non-negative"
        elif length <= 0 then
            return Error "DownloadRange: length must be positive"
        else
            let! result = store.Download(container, blobName)

            match result with
            | Error e -> return Error e
            | Ok bytes ->
                if offset >= int64 bytes.Length then
                    return Ok Array.empty
                else
                    let start = int offset
                    let count = min length (bytes.Length - start)
                    return Ok(Array.sub bytes start count)
    }

/// The one-line refusal every implementation without a
/// bounded multi-part commit primitive returns. Paired with
/// `CanComposeFrom = false`; the two are the complete adoption for a
/// custom `IBlobStorage` that does not want to compose.
let composeNotSupported (implementation: string) : Async<Result<int64, ComposeRefusal>> =
    async.Return(
        Error(
            ComposeRefusal.NotSupported(
                sprintf
                    "%s has no bounded-memory multi-part commit primitive; callers assemble through memory instead"
                    implementation
            )
        )
    )

/// Shared download-then-concatenate-then-upload fallback for
/// `IBlobStorage.ComposeFrom`. Correct against the contract semantics
/// but NOT cheap: it materialises the whole result, which is the cost
/// the member exists to avoid.
///
/// It is deliberately NOT what an implementation should reach for by
/// default, and an implementation that delegates here should still
/// declare `CanComposeFrom = false` — that flag is how the media
/// library decides whether a streaming commit is worth attempting, so a
/// store that answers `true` and then buffers the object has told the
/// one caller that cares exactly the wrong thing. Delegate here when a
/// custom store needs the member to WORK before it can be made to work
/// cheaply.
let composeFromViaDownload
    (store: IBlobStorage)
    (container: string)
    (targetBlobName: string)
    (sourceBlobNames: string list)
    : Async<Result<int64, ComposeRefusal>> =
    async {
        if List.isEmpty sourceBlobNames then
            return Error(ComposeRefusal.ComposeFailed "ComposeFrom: at least one source blob is required")
        else
            let mutable failure = None
            let parts = ResizeArray<byte[]>()

            for name in sourceBlobNames do
                if failure.IsNone then
                    match! store.Download(container, name) with
                    | Error e -> failure <- Some(ComposeRefusal.ComposeFailed e)
                    | Ok bytes -> parts.Add bytes

            match failure with
            | Some e -> return Error e
            | None ->
                let joined = Array.concat parts

                match! store.Upload(container, targetBlobName, joined) with
                | Error e -> return Error(ComposeRefusal.ComposeFailed e)
                | Ok _ -> return Ok(int64 joined.Length)
    }

/// Shared default for `IBlobStorage.Erase`. Every concrete
/// implementation delegates to this — the algorithm is the same
/// across Azure / S3 / GCS / local / in-memory because it is
/// expressed purely in terms of `List` + `Delete` / `Upload`.
/// Kept out of the interface so implementations stay free to
/// override with a backend-native bulk delete later.
let eraseByPrefix
    (store: IBlobStorage)
    (container: string)
    (prefix: string)
    (policy: ErasurePolicy)
    (dryRun: bool)
    : Async<Result<ErasureSummary, ErasureError>> =
    async {
        if Erasure.isBlankSubject prefix then
            return
                Result.Ok {
                    HandlerName = "blobs"
                    RecordsAffected = 0
                    Note = Some "blank prefix — no-op (would otherwise match every blob)"
                }
        else
            let! names = store.List(container, prefix)

            if dryRun || List.isEmpty names then
                let verb =
                    match policy with
                    | ErasurePolicy.HardDelete -> "deleted"
                    | _ -> "tombstoned"

                return
                    Result.Ok {
                        HandlerName = "blobs"
                        RecordsAffected = names.Length
                        Note = Some(sprintf "%d blob(s) would be %s under %s/%s" names.Length verb container prefix)
                    }
            else
                let marker = System.Text.Encoding.UTF8.GetBytes Erasure.TombstoneMarker

                let! outcomes =
                    names
                    |> List.map (fun name -> async {
                        match policy with
                        | ErasurePolicy.HardDelete ->
                            let! r = store.Delete(container, name)

                            return
                                match r with
                                | Ok() -> true
                                | Error _ -> false
                        | ErasurePolicy.Tombstone
                        | ErasurePolicy.RetainPerCompliance ->
                            let! r = store.Upload(container, name, marker)

                            return
                                match r with
                                | Ok _ -> true
                                | Error _ -> false
                    })
                    |> Async.Parallel

                let succeeded = outcomes |> Array.filter id |> Array.length
                let failed = outcomes.Length - succeeded

                let verb =
                    match policy with
                    | ErasurePolicy.HardDelete -> "deleted"
                    | _ -> "tombstoned"

                let summary = {
                    HandlerName = "blobs"
                    RecordsAffected = succeeded
                    Note = Some(sprintf "%d blob(s) %s under %s/%s" succeeded verb container prefix)
                }

                if failed = 0 then
                    return Result.Ok summary
                else
                    return
                        Result.Error(
                            HandlerPartialFailure(
                                "blobs",
                                summary,
                                sprintf "%d of %d blob op(s) failed" failed outcomes.Length
                            )
                        )
    }
// ─── Conditional writes (the ETag seam) ─────────────────────────────
//
// Optional capability interface for backends that support optimistic
// concurrency on blob writes. Deliberately NOT members on
// `IBlobStorage`: thirteen in-tree implementers (plus consumer-side
// custom stores) implement that interface, so new abstract members
// would be a breaking consumer-facing sweep. Backends that support
// conditional writes implement THIS interface alongside
// `IBlobStorage`. A wrapper over another store offers it whatever it
// wraps, and says through `IConditionalWriteCapability` whether the store
// beneath honours it, so consumers ask through `ConditionalBlobStorage.tryOf`
// rather than a type-test of their own —
//
//     match ConditionalBlobStorage.tryOf blobStorage with
//     | Some cas -> // ETag-guarded path
//     | None -> // fallback: per-key serialisation (the standing interim guard)
//
// ETags are OPAQUE per-provider tokens — a content hash locally, the
// native ETag / generation on cloud backends. Callers never parse
// them; the only valid operations are "carry the token from a
// `DownloadWithETag`" and "hand it back via `IfMatch`".

/// Precondition for a conditional upload.
type ETagCondition =
    /// Write only if the blob's current etag equals this token —
    /// the read-modify-write guard.
    | IfMatch of etag: string
    /// Write only if the blob does not exist — create-only semantics
    /// (lease/lock acquisition, first-writer-wins).
    | IfAbsent

/// Why a conditional upload was refused.
type ConditionalWriteError =
    /// The precondition failed. `currentETag = Some t` — the blob
    /// exists at `t` (stale `IfMatch`, or `IfAbsent` losing the
    /// create race); `None` — the blob is absent but `IfMatch`
    /// expected it.
    | ETagMismatch of currentETag: string option
    /// Infrastructure failure unrelated to the precondition.
    | ConditionalWriteFailure of message: string

/// Optimistic-concurrency capability over blob storage. Implementations
/// MUST make `UploadWithETag` atomic with respect to concurrent
/// conditional uploads on the same `(container, blobName)` — that
/// atomicity is the entire point of the seam. Scope discipline and
/// path rules match `IBlobStorage`.
type IConditionalBlobStorage =
    /// Download content together with the etag token to hand back via
    /// `IfMatch`. `Error` on absent blob or storage failure.
    abstract DownloadWithETag: container: string * blobName: string -> Async<Result<byte[] * string, string>>

    /// Conditionally upload. Returns the NEW etag on success, a typed
    /// `ConditionalWriteError` otherwise. A refused precondition
    /// (`ETagMismatch`) leaves the stored blob untouched.
    abstract UploadWithETag:
        container: string * blobName: string * content: byte[] * condition: ETagCondition ->
            Async<Result<string, ConditionalWriteError>>

/// Whether a store that offers `IConditionalBlobStorage` honours it. A
/// wrapper over another store offers that interface whatever it wraps, and
/// answers here for the store beneath it. A store that does not implement
/// this interface honours the conditional writes it offers.
type IConditionalWriteCapability =
    /// `false` when every conditional call answers a failure, because the
    /// store beneath offers no conditional writes.
    abstract HonoursConditionalWrites: bool

#if !FABLE_COMPILER
/// The one answer to whether a store takes conditional writes.
[<RequireQualifiedAccess>]
module ConditionalBlobStorage =

    /// The conditional writes `storage` honours: `None` for a store that
    /// offers none, and for a wrapper over such a store.
    let tryOf (storage: IBlobStorage) : IConditionalBlobStorage option =
        match storage with
        | :? IConditionalWriteCapability as capability when not capability.HonoursConditionalWrites -> None
        | :? IConditionalBlobStorage as cas -> Some cas
        | _ -> None
#endif

// ─── Time-bound direct-download URLs (the signing seam) ─────────────
//
// Streaming a multi-MB original through the server on every download is
// wasteful once a deployment sits on object storage that can mint its
// own time-bounded URL: hand the client the URL and the bytes never
// touch the app tier.
//
// Deliberately NOT members on `IBlobStorage`, for the same reason as
// the ETag seam above — thirteen in-tree implementers plus consumer-side
// custom stores would break — and for a second reason the ETag seam
// does not have: signing is not merely *unimplemented* on the local
// filesystem, it is *meaningless* there. There is no URL to hand out.
// A capability the default backend can never satisfy belongs behind a
// probe, not in the contract every backend must answer (GP 3).
//
//     match blobStorage with
//     | :? ISignedUrlBlobStorage as s -> // may still decline — see below
//     | _ -> // proxy the bytes
//
// There are two levels of "no", and they answer different questions:
//
//   * the type test fails  — this backend family cannot sign at all
//                            (local filesystem, in-memory test doubles).
//   * `NotConfigured`      — this backend family can, but THIS instance
//                            was not given what signing needs: a GCS
//                            client on Application Default Credentials
//                            holds no service-account key, an Azure
//                            client built from a SAS-token connection
//                            string holds no account key.
//
// Both mean the same thing to a caller — fall back to proxying — so
// `BlobStorage.trySignedUrl` collapses them to `Ok None` and a caller
// writes one branch, not two. `SigningFailed` is the third answer and
// is emphatically NOT a fallback: an operational failure surfaces,
// because silently shipping the megabytes a deployment deliberately
// chose to keep out of the response is the one outcome nobody asked
// for.
//
// **Scope discipline is the CALLER's, and it is load-bearing here.** A
// signed URL is a bearer token: whoever holds it reads the object until
// it expires, with no further authorisation check. The scope gate must
// therefore run BEFORE the mint, never after and never on the URL —
// `container` is scope-derived exactly as everywhere else on
// `IBlobStorage` (GP 4), so a caller that resolves the scope first and
// signs second cannot mint across tenants.

/// Why a signed-URL mint did not produce a URL. Qualified access —
/// `NotConfigured` is a common word and already names an unrelated
/// `CredentialStatus` case in the server tier.
[<RequireQualifiedAccess>]
type SignedUrlRefusal =
    /// The backend implements the capability but this instance has no
    /// signing material (ADC-only GCS, SAS-credential Azure, …).
    /// Advisory only — callers fall back to proxying. `reason` is a
    /// diagnostic for logs, never shown to an end user.
    | NotConfigured of reason: string
    /// The mint was attempted and failed operationally. Callers surface
    /// this rather than falling back.
    | SigningFailed of message: string

/// Time-bound direct-download capability over blob storage. A backend
/// that can mint a URL the client fetches straight from object storage
/// implements this alongside `IBlobStorage`; callers probe by type test
/// (or via `BlobStorage.trySignedUrl`).
///
/// **Read-only, single-object, expiring.** An implementation MUST grant
/// read access to exactly the named blob and MUST bound the grant by
/// `ttl`. Minting is expected to be a *local* operation — no network
/// round trip, no existence check — so callers that already established
/// existence (via `GetMetadata`) pay nothing extra. A URL for a blob
/// that does not exist is therefore permitted to be minted; it simply
/// 404s when fetched.
type ISignedUrlBlobStorage =
    /// Mint a read-only URL for `container`/`blobName`, valid for `ttl`
    /// from now. `container` must be a scope-derived name and the
    /// caller's scope check must already have passed (see the seam
    /// notes above).
    abstract SignedUrl: container: string * blobName: string * ttl: TimeSpan -> Async<Result<string, SignedUrlRefusal>>