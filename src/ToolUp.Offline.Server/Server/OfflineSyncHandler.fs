// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.Offline.OfflineSyncHandler

open System
open System.Text
open System.Text.Json
open Microsoft.AspNetCore.Http
open ToolUp.Remoting.Json.SystemTextJson
open ToolUp.Platform
open ToolUp.Platform.EntityTypes
open ToolUp.Platform.Infra.IEntityStore
open ToolUp.Offline
open ToolUp.Offline.OfflineSyncApi
open ToolUp.Platform.Infra
open ToolUp.Platform.Compose

// ─── The offline replay handler ──────────────────────────────────────
//
// Builds a per-request `IOfflineSyncApi` from the resolved
// `AccessContext` and the DI-resolved `IEntityStore`. Five properties
// are load-bearing and each is enforced here rather than trusted from
// the wire:
//
//  1. **The scope is SERVER-resolved.** `QueuedMutation.ScopeId` is
//     echoed back for the client's own bookkeeping and is never used to
//     address storage. A mutation naming a scope the caller does not
//     hold is `Rejected`, not silently redirected — a client that has
//     been offline across a team switch must be told, not quietly
//     written into whichever scope it last saw.
//
//  2. **Conflict is detected BY THE STORE, through the seam's
//     compare-and-set.** A handler that read the head version and
//     compared it against `QueuedMutation.BaseVersion` itself would have
//     a window of its own (`IEntityStore.Save` assigns
//     `max(existing) + 1` unconditionally, so a server edit landing
//     between the read and the save is clobbered anyway). The replay
//     goes through `SaveIfVersion` / `DeleteIfVersion` with the
//     mutation's `BaseVersion` as the expectation, so the head compare
//     and the write are one act inside the store, and a moved head
//     comes back typed as `EntityError.VersionConflict`. The handler's
//     job is to hand that expectation over — an adapter's `Apply` that
//     saves through the unconditional `Save` instead has opted out of
//     the conflict story, which is why `OfflineReplayError` makes the
//     conflict a distinct case rather than a message.
//
//  3. **Replay is typed through a registration, not reflected.** The
//     wire carries `byte[]`; the store's `Save<'T>` needs the real
//     record so its indexes and full-text extractors run. Only the
//     module that owns the entity knows `'T`, so it registers an
//     `OfflineEntityReplay` — the same shape, and for the same reason,
//     as `IDataMigrator.Migrate` (sanctioned erasure boundary 7). An
//     unregistered entity type is `Rejected`; it is never guessed at.
//
//  4. **The payload is the entity the mutation names.** The adapter
//     writes through a store that admits only the mutation's own
//     `(EntityType, EntityId)`: a payload whose `Id` or `Type` differs
//     is `Rejected` before anything is written, whichever adapter
//     carried it. Without that, a mutation could be checked against one
//     entity and write another.
//
//  5. **Each entity type says who may write it.** Every registration
//     carries an authorizer, asked once per mutation with the caller's
//     resolved `AccessContext`; there is no default-allow, and a
//     registration without one is refused when the handler is composed.
//     A refused mutation is `Rejected` and the rest of its batch goes on.

// ─── Replay registration ─────────────────────────────────────────────

/// Everything a replay function is given. All state arrives by
/// parameter — nothing is closure-captured between calls (portability
/// rule 4), so the same registration is safe under any request
/// concurrency.
type OfflineReplayContext = {
    Store: IEntityStore
    /// Server-resolved storage scope. Authoritative.
    ScopeId: string
    /// Server-resolved caller. The `Principal` of the `EntityPrincipal` the
    /// handler builds per mutation and hands to `Apply`.
    UserId: UserId
}

/// Why a replay adapter could not apply a mutation.
type OfflineReplayError =
    /// The head moved past the version the mutation was queued against
    /// — the store's `EntityError.VersionConflict`, surfaced as its own
    /// case so the handler turns it into the `Conflict` outcome the user
    /// resolves rather than a `Rejected` the client drops.
    | ReplayConflict of expected: int * actual: int
    /// Anything else — a payload that does not deserialise, an
    /// unregistered shape, a storage failure. The message reaches the
    /// client as `Rejected`.
    | ReplayRejected of string

/// What an entity type's authorizer is asked about one replayed mutation.
/// Every field is server-resolved or taken from the queued mutation the
/// scope guard has already admitted.
type OfflineReplayRequest = {
    /// The caller, as the platform's auth middleware resolved it.
    Access: AccessContext
    /// Server-resolved storage scope the write would land in.
    ScopeId: string
    EntityType: string
    EntityId: string
    Operation: MutationOp
}

/// May this caller replay this mutation? `Error` carries the reason the
/// client is shown with its `Rejected` outcome. `WriteGate.requireDescribed`
/// over the entity type's surface is the platform's Owner/Admin rule in
/// this shape.
type OfflineReplayAuthorizer = OfflineReplayRequest -> Async<Result<unit, string>>

/// Per-entity-type replay adapter. Registered by the module that owns
/// the entity record, because only it knows the record's shape.
///
/// Both functions return `Result` rather than raising: a malformed
/// offline payload is an expected outcome (the queue may hold bytes
/// written by an older client build), and it must become a `Rejected`
/// the client can drop rather than a 500 it retries forever.
type OfflineEntityReplay = {
    /// `EntityFieldsCore.Type` this adapter handles.
    EntityType: string
    /// Asked before every replayed save or delete of this type. Required:
    /// a type nobody has said may be written offline is not written.
    Authorize: OfflineReplayAuthorizer
    /// Current server bytes + version for one id. `Ok None` when the
    /// entity does not exist. Read when a replay conflicts, so the
    /// client can show both documents.
    Current: OfflineReplayContext -> string -> Async<Result<(byte[] * int) option, string>>
    /// Deserialise `payload` and persist it via
    /// `IEntityStore.SaveIfVersion`, passing the `EntityPrincipal` the
    /// handler built for the mutation — the real caller plus the
    /// mutation's replay provenance, which is what makes the store's one
    /// lifecycle row for the version carry the origination time — and
    /// stating the `int` argument, the mutation's
    /// `BaseVersion`, as the expected version. Returns the saved bytes
    /// and the version the store assigned, or `ReplayConflict` when the
    /// head has moved. An adapter that persists through the unconditional
    /// `Save` instead has opted out of conflict detection for its entity
    /// type; one that substitutes its own actor has opted out of the
    /// provenance. `OfflineEntityReplay.ofJson` is the reference shape.
    ///
    /// The `Store` in the context admits writes to the mutation's own
    /// `(EntityType, EntityId)` only, so an adapter cannot persist a
    /// payload that names another entity.
    Apply: OfflineReplayContext -> EntityPrincipal -> int -> byte[] -> Async<Result<byte[] * int, OfflineReplayError>>
}

/// Shared JSON setup — the SAME converter set `BlobEntityStore` uses to
/// serialise entities, so bytes taken off the offline queue round-trip
/// through DUs, options and Maps exactly as a live write would. Using a
/// different serialiser here would be a silent wire fork.
module private Json =
    let private options = PlatformJson.options

    let serialize<'T> (value: 'T) : string =
        JsonSerializer.Serialize(value, options)

    let deserialize<'T> (json: string) : 'T =
        JsonSerializer.Deserialize<'T>(json, options)

module OfflineEntityReplay =
    /// The one-liner registration for a JSON-serialised entity record.
    ///
    /// ```fsharp
    /// let replays = [ OfflineEntityReplay.ofJson<Inspection> "Inspection" mayWriteInspections ]
    /// ```
    ///
    /// `entityType` is passed explicitly rather than reflected off
    /// `typeof<'T>.Name` because the entity's registered `Type` string
    /// is a wire value that may deliberately differ from the CLR type
    /// name — inferring it would work until the first renamed record
    /// and then silently stop matching.
    let ofJson<'T> (entityType: string) (authorize: OfflineReplayAuthorizer) : OfflineEntityReplay = {
        EntityType = entityType
        Authorize = authorize

        Current =
            fun ctx entityId -> async {
                match! ctx.Store.Get<'T>(ctx.ScopeId, entityType, entityId) with
                | Error(EntityError.NotFound _) -> return Ok None
                | Error err -> return Error(EntityError.message err)
                | Ok entity ->
                    match tryGetEntityFields entity with
                    | Error msg -> return Error msg
                    | Ok core ->
                        let bytes = Encoding.UTF8.GetBytes(Json.serialize<'T> entity)
                        return Ok(Some(bytes, core.Version))
            }

        Apply =
            fun ctx actor expectedVersion payload -> async {
                let parsed =
                    try
                        Ok(Json.deserialize<'T> (Encoding.UTF8.GetString payload))
                    with ex ->
                        Error(
                            ReplayRejected(
                                sprintf "offline payload for '%s' did not deserialise: %s" entityType ex.Message
                            )
                        )

                match parsed with
                | Error err -> return Error err
                | Ok entity ->
                    match! ctx.Store.SaveIfVersion<'T>(ctx.ScopeId, actor, entity, expectedVersion) with
                    | Error(EntityError.VersionConflict(_, _, expected, actual)) ->
                        return Error(ReplayConflict(expected, actual))
                    | Error err -> return Error(ReplayRejected(EntityError.message err))
                    | Ok entityRef ->
                        // Re-read so the bytes handed back are exactly
                        // what the store now holds (the store rewrites
                        // the Version field on the way in, and may run
                        // registered index extractors that normalise
                        // fields). Returning the request bytes would
                        // hand the client a document that disagrees
                        // with the server on version — the precise
                        // state that manufactures the NEXT conflict.
                        match! ctx.Store.Get<'T>(ctx.ScopeId, entityType, entityRef.Id) with
                        | Error err -> return Error(ReplayRejected(EntityError.message err))
                        | Ok saved -> return Ok(Encoding.UTF8.GetBytes(Json.serialize<'T> saved), entityRef.Version)
            }
    }

// ─── Handler options ─────────────────────────────────────────────────

/// Composition-time options for the sync handler.
///
/// **The audit row an applied replay records.** One
/// lifecycle row per applied version — `EntityCreated` / `EntityUpdated`
/// / `EntityDeleted` — carrying the REAL user in `UserId` and, in
/// `EntityLifecycleEventPayload.Replay`, the mutation's origination time
/// (`EnqueuedAt`), the server's application time and the queue entry's
/// mutation id. The ENTITY STORE records it: the handler
/// builds an `EntityPrincipal` per mutation — the caller, replaying with that
/// provenance — and passes it on the seam call, so the store's own row
/// for the version is the provenance-carrying one and there is no second
/// row to suppress. It goes through the store's `IAuditLog` like every
/// other lifecycle row, so the row's `OccurredAt` is the write time: that
/// is what keeps it visible to the audit replicator, whose cursor filters
/// on `OccurredAt` and would never deliver a row backdated behind it (a
/// row the handler wrote to an `IEventStore` itself, stamped with the
/// origination time, would be exactly that).
///
/// The handler therefore holds no audit log of its own. Compose the
/// entity store with one (`BlobEntityStore`'s `auditLog` argument, or the
/// SQL companion's) and every replay is audited; a store composed without
/// one records nothing, exactly as it records nothing for a live write.
type OfflineSyncOptions = {
    /// Per-entity-type replay adapters. An entity type absent here is
    /// `Rejected` — the handler never guesses a record shape.
    Replays: OfflineEntityReplay list
    /// Ceiling on one `ApplyBatch` call. A reconnecting client with a
    /// large backlog is drained across several batches rather than in
    /// one unbounded request — the drain is resumable by construction,
    /// so a smaller ceiling costs round trips, never correctness.
    MaxBatchSize: int
}

module OfflineSyncOptions =
    /// Refuse a registration set the handler could not serve safely: an
    /// adapter with no authorizer, a blank entity type, or two adapters
    /// for one type (the second would be silently shadowed, and with it
    /// whichever authorizer it carried). Raises `ArgumentException`.
    let validate (options: OfflineSyncOptions) : unit =
        for replay in options.Replays do
            if String.IsNullOrWhiteSpace replay.EntityType then
                invalidArg (nameof options) "an offline replay adapter names its entity type"
            elif isNull (box replay.Authorize) then
                invalidArg
                    (nameof options)
                    $"the offline replay adapter for '{replay.EntityType}' has no authorizer; every replayed entity type says who may write it"

        match
            options.Replays
            |> List.countBy _.EntityType
            |> List.tryFind (fun (_, count) -> count > 1)
        with
        | Some(entityType, _) ->
            invalidArg (nameof options) $"two offline replay adapters are registered for '{entityType}'"
        | None -> ()

    /// No replays registered, batches of 50.
    let defaults: OfflineSyncOptions = { Replays = []; MaxBatchSize = 50 }

    let withReplays (replays: OfflineEntityReplay list) (options: OfflineSyncOptions) : OfflineSyncOptions = {
        options with
            Replays = replays
    }

// ─── Request-scope resolution ────────────────────────────────────────

/// Mirrors `FormApiHandler.resolveAccessContext` — the stamp left by
/// the platform's auth middleware, with a defensive fallback so a
/// misconfigured pipeline yields an anonymous context rather than a
/// null-reference deep in a write path.
let private resolveAccessContext (ctx: HttpContext) : AccessContext =
    match AccessContext.ofItems ctx.Items with
    | Some ac -> ac
    | _ -> AccessContext.unresolved "OfflineSyncHandler"

let private resolveScopeId (ctx: HttpContext) (accessContext: AccessContext) : string =
    match AccessContext.scopeOf ctx.Items with
    | Some scope -> scope.ScopeId
    | _ -> accessContext.UserId

// ─── Audit ───────────────────────────────────────────────────────────

module private ReplayAudit =
    /// The actor an applied replay is written as: the real
    /// caller, replaying with the mutation's provenance — origination
    /// time (the queue's `EnqueuedAt`), application time, queue mutation
    /// id. The entity store stamps it on the ONE lifecycle row it records
    /// for the version, so "edited offline at T1, landed at T2" survives
    /// on the row itself rather than in a second row beside it.
    let actor (userId: string) (mutation: QueuedMutation) (replayedAt: DateTime) : EntityPrincipal =
        EntityPrincipal.ofPrincipal userId
        |> EntityPrincipal.replaying {
            OriginatedAt = mutation.EnqueuedAt.UtcDateTime
            ReplayedAt = replayedAt
            MutationId = mutation.Id
        }

// ─── The replay target ───────────────────────────────────────────────

module private ReplayTarget =
    let private refusal (mutation: QueuedMutation) (entityType: string) (entityId: string) =
        Error(
            InvalidEntityShape(
                sprintf
                    "offline payload names entity '%s/%s' but the mutation was queued for '%s/%s' - a replay writes only the entity it names"
                    entityType
                    entityId
                    mutation.EntityType
                    mutation.EntityId
            )
        )

    let private admits (mutation: QueuedMutation) (entityType: string) (entityId: string) =
        entityType = mutation.EntityType && entityId = mutation.EntityId

    let private checkEntity (mutation: QueuedMutation) (entity: 'T) : Result<unit, EntityError> =
        match tryGetEntityFields entity with
        | Error msg -> Error(InvalidEntityShape msg)
        | Ok core when admits mutation core.Type core.Id -> Ok()
        | Ok core -> refusal mutation core.Type core.Id

    /// `store`, admitting writes to the mutation's own `(EntityType,
    /// EntityId)` only. Reads pass through: the conflict read and the
    /// adapter's re-read address the same entity anyway.
    let guard (mutation: QueuedMutation) (store: IEntityStore) : IEntityStore =
        { new IEntityStore with
            member _.Save<'T>(scopeId, actor, entity: 'T) = async {
                match checkEntity mutation entity with
                | Error err -> return Error err
                | Ok() -> return! store.Save<'T>(scopeId, actor, entity)
            }

            member _.SaveIfVersion<'T>(scopeId, actor, entity: 'T, expectedVersion) = async {
                match checkEntity mutation entity with
                | Error err -> return Error err
                | Ok() -> return! store.SaveIfVersion<'T>(scopeId, actor, entity, expectedVersion)
            }

            member _.Delete(scopeId, actor, entityType, entityId) =
                if admits mutation entityType entityId then
                    store.Delete(scopeId, actor, entityType, entityId)
                else
                    async.Return(refusal mutation entityType entityId)

            member _.DeleteIfVersion(scopeId, actor, entityType, entityId, expectedVersion) =
                if admits mutation entityType entityId then
                    store.DeleteIfVersion(scopeId, actor, entityType, entityId, expectedVersion)
                else
                    async.Return(refusal mutation entityType entityId)

            member _.Get<'T>(scopeId, entityType, entityId) =
                store.Get<'T>(scopeId, entityType, entityId)

            member _.GetVersion<'T>(scopeId, entityType, entityId, version) =
                store.GetVersion<'T>(scopeId, entityType, entityId, version)

            member _.ListVersions<'T>(scopeId, entityType, entityId) =
                store.ListVersions<'T>(scopeId, entityType, entityId)

            member _.FindByIndex<'T>(scopeId, entityType, indexName, value) =
                store.FindByIndex<'T>(scopeId, entityType, indexName, value)

            member _.Count(scopeId, entityType) = store.Count(scopeId, entityType)

            member _.ListAll<'T>(scopeId, entityType, skip, take) =
                store.ListAll<'T>(scopeId, entityType, skip, take)

            member _.Query<'T>(scopeId, query) = store.Query<'T>(scopeId, query)
        }

// ─── The handler ─────────────────────────────────────────────────────

/// Apply one mutation. Pure with respect to the handler — everything it
/// needs arrives by parameter, so `ApplyBatch` is a fold over this.
let private applyOne
    (options: OfflineSyncOptions)
    (access: AccessContext)
    (replayCtx: OfflineReplayContext)
    (mutation: QueuedMutation)
    : Async<SyncOutcome> =
    async {
        // Guard 1 — the mutation must belong to the caller's scope. An
        // empty ScopeId is treated as "the client did not say", which
        // is legitimate for a single-scope deployment.
        if mutation.ScopeId <> "" && mutation.ScopeId <> replayCtx.ScopeId then
            return
                Rejected(
                    sprintf
                        "mutation was queued against scope '%s' but the caller resolves to '%s' — re-queue it under the active team"
                        mutation.ScopeId
                        replayCtx.ScopeId
                )
        else
            match options.Replays |> List.tryFind (fun r -> r.EntityType = mutation.EntityType) with
            | None ->
                return
                    Rejected(
                        sprintf
                            "no offline replay adapter registered for entity type '%s' — register one with OfflineEntityReplay.ofJson"
                            mutation.EntityType
                    )
            | Some replay ->
                let! verdict =
                    replay.Authorize {
                        Access = access
                        ScopeId = replayCtx.ScopeId
                        EntityType = mutation.EntityType
                        EntityId = mutation.EntityId
                        Operation = mutation.Operation
                    }

                match verdict with
                | Error reason ->
                    return
                        Rejected(
                            sprintf
                                "not permitted to %s '%s/%s': %s"
                                (MutationOp.name mutation.Operation)
                                mutation.EntityType
                                mutation.EntityId
                                reason
                        )
                | Ok() ->
                    // Guard 2 — conflict detection, performed by the store:
                    // the mutation's `BaseVersion` is the expectation handed
                    // to the seam's compare-and-set, so the head compare and
                    // the write are one act. The head moved under the offline
                    // edit => the user chooses, with both documents in hand.
                    // An entity created offline (BaseVersion = 0) conflicts
                    // only if something now exists at that id.
                    let conflict () = async {
                        match! replay.Current replayCtx mutation.EntityId with
                        | Error msg -> return Rejected msg
                        | Ok current ->
                            let serverBytes =
                                match current with
                                | Some(bytes, _) -> bytes
                                | None -> Array.empty

                            return Conflict(mutation.Payload, serverBytes)
                    }

                    // The write carries its actor: the caller,
                    // replaying with this mutation's provenance. The store
                    // stamps it on the one lifecycle row it records for the
                    // version; nothing is emitted here and nothing has to be
                    // suppressed. The compare-and-set is untouched: the
                    // actor rides the seam call, it does not change what the
                    // seam is asked.
                    let actor = ReplayAudit.actor replayCtx.UserId.Value mutation DateTime.UtcNow

                    match mutation.Operation with
                    | DeleteOp ->
                        match!
                            replayCtx.Store.DeleteIfVersion(
                                replayCtx.ScopeId,
                                actor,
                                mutation.EntityType,
                                mutation.EntityId,
                                mutation.BaseVersion
                            )
                        with
                        | Error(EntityError.VersionConflict _) -> return! conflict ()
                        | Error err -> return Rejected(EntityError.message err)
                        | Ok() -> return Applied Array.empty
                    | SaveOp ->
                        let targetCtx = {
                            replayCtx with
                                Store = ReplayTarget.guard mutation replayCtx.Store
                        }

                        match! replay.Apply targetCtx actor mutation.BaseVersion mutation.Payload with
                        | Error(ReplayConflict _) -> return! conflict ()
                        | Error(ReplayRejected msg) -> return Rejected msg
                        | Ok(savedBytes, _) -> return Applied savedBytes
    }

/// Per-request API record over a resolved entity store. `offlineSyncApi`
/// below is the entry point that composes it.
let private apiFor (store: IEntityStore) (options: OfflineSyncOptions) (ctx: HttpContext) : IOfflineSyncApi =
    let accessContext = resolveAccessContext ctx
    let scopeId = resolveScopeId ctx accessContext

    let replayCtx: OfflineReplayContext = {
        Store = store
        ScopeId = scopeId
        UserId = UserId accessContext.UserId
    }

    {
        Apply = fun mutation -> applyOne options accessContext replayCtx mutation

        ApplyBatch =
            fun mutations -> async {
                // Truncate rather than refuse: the client's drain loop
                // is resumable, so a batch over the ceiling costs it
                // one more round trip and nothing else. Refusing would
                // strand a client whose backlog grew past the limit.
                let admitted = mutations |> List.truncate (max 1 options.MaxBatchSize)
                let mutable results = []

                for mutation in admitted do
                    let! outcome = applyOne options accessContext replayCtx mutation

                    results <-
                        {
                            MutationId = mutation.Id
                            Outcome = outcome
                        }
                        :: results

                return List.rev results
            }

        FetchCurrent =
            fun request -> async {
                match options.Replays |> List.tryFind (fun r -> r.EntityType = request.EntityType) with
                | None -> return None
                | Some replay ->
                    match! replay.Current replayCtx request.EntityId with
                    | Ok(Some(bytes, _)) -> return Some bytes
                    | Ok None
                    | Error _ -> return None
            }
    }

/// The offline sync API over `store`, one per request: the repo's standard
/// `HttpContext -> IOfflineSyncApi` handler factory (see
/// `AlgorithmCatalogApiHandler`), mounted with `makeApi` and
/// `OfflineSyncApi.routeBuilder`. Applied to the store
/// and the options it validates the registrations (`OfflineSyncOptions.validate`)
/// there and then, so a registration without an authorizer fails when the
/// handler is composed, not on the first request:
///
/// ```fsharp
/// let offline = offlineSyncApi entityStore options   // raises here on a bad registration
/// makeApi offline
/// ```
let offlineSyncApi (store: IEntityStore) (options: OfflineSyncOptions) : HttpContext -> IOfflineSyncApi =
    OfflineSyncOptions.validate options
    apiFor store options