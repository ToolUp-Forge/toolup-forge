// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

namespace ToolUp.Platform.Infra

open ToolUp.Platform

open System
open System.Text.Json
open ToolUp.Remoting.Json.SystemTextJson

// ─── Model lines — a stable name for the current promoted artifact ──────
//
// Every refit is a new artifact: its composite key carries the vintage it
// read. A deployment, a forecast declaration or an assistant must not have to
// name today's artifact, so a MODEL LINE is a stable name that resolves to the
// artifact currently promoted onto it, with the append-only history of every
// promotion that put it there.
//
// **The history is the line.** A line is its history and nothing else: the
// current artifact is the last entry, and "which artifact did line N name at
// T" is the last entry recorded at or before T. Nothing is ever deleted or
// rewritten; a rollback is a promotion of an earlier artifact, recorded like
// any other. A resolution therefore changes only when a promotion (or a
// vacancy) is recorded, and two clones reading the same store resolve the
// same artifact for the same instant.
//
// **A promotion onto a line is not a lifecycle transition.** It moves no
// artifact's status: the artifact must already be `Approved`, and the one it
// displaces stays `Approved`, which is what keeps a rollback possible. The
// lifecycle is driven through the author-agnostic transition seam
// (`ModelTransition.invoke`) exactly as before; this file reuses that seam's
// author (a person, a peer or a policy) and its declared grant: an author may
// promote onto a line when its grant admits `Approved`. Retiring the current
// artifact through `ModelLines.retire` drives the seam to `Retired` and
// records a vacancy, so the line states that it has no current artifact. An
// artifact retired by another route is stated too, at resolution.
//
// **Two stores, one contract.** `BlobModelLineStore` keeps each line as one
// strictly versioned data object whose every version carries the whole
// history, appended through a version claim; `InMemoryModelLineStore` is the
// process-local store for tests and single-process tools. An append states
// the history length it read, so two writers never lose each other's entry.
//
// Six portability rules (GP 12): identity by value (scope id, line name,
// artifact key, author labels); async at every boundary; refusals are typed
// data; stateless between calls (every read comes from the store); ordering
// only within one line; the instants are the caller's clock, recorded.
//
// **The history is the record; the audit row is the notice.** Every act that
// changes a line writes one `ModelLineChanged` row after its entry lands,
// from `ModelLines.promote` and `ModelLines.retire`, so every caller is
// covered, a policy's promotion included. The row follows the composed audit
// failure policy exactly as the registry's own transition row does: under
// `RefuseAction` a row that cannot be written refuses the act to its caller
// (`AuditWriteRefusedException`), and the entry, already in the history,
// stands as the record. A refused act writes no row.

/// One recorded act on a line: a promotion of an artifact, or the vacancy
/// left by retiring the current one.
type ModelLineEntry = {
    /// The entry's 1-based position in the line's history.
    Sequence: int
    /// `promoted` or `vacated` (`ModelLineEntry.Promoted` / `.Vacated`).
    Kind: string
    /// The composite-key hash of the artifact promoted, or of the artifact
    /// whose retirement vacated the line.
    ArtifactKey: string
    /// `user` / `peer` / `policy` — `ModelTransitionAuthor.kind`.
    AuthorKind: string
    /// `ModelTransitionAuthor.id`.
    AuthorId: string
    /// `local` or `peer` — the channel the author's act arrived on.
    Channel: string
    /// The author's stated reason; empty when none was given.
    Reason: string
    RecordedAt: DateTimeOffset
}

[<RequireQualifiedAccess>]
module ModelLineEntry =

    /// The kind of an entry that promoted an artifact onto the line.
    [<Literal>]
    let Promoted = "promoted"

    /// The kind of an entry recording that the current artifact was retired.
    [<Literal>]
    let Vacated = "vacated"

/// A model line: a stable name in one scope and its append-only history.
type ModelLine = {
    ScopeId: string
    Name: string
    /// Every entry, oldest first. Never empty for a stored line.
    History: ModelLineEntry list
}

/// Why a line has no artifact to resolve to at an instant. Stated, never an
/// empty answer.
[<RequireQualifiedAccess>]
type ModelLineVacancy =
    /// Nothing had been promoted onto the line by that instant.
    | NotYetPromoted
    /// The artifact that was current was retired through the line.
    | Vacated of artifactKey: string
    /// The current artifact was retired by a route that did not record it on
    /// the line; the registry says so.
    | RetiredOutsideLine of artifactKey: string

[<RequireQualifiedAccess>]
module ModelLineVacancy =

    let describe (vacancy: ModelLineVacancy) : string =
        match vacancy with
        | ModelLineVacancy.NotYetPromoted -> "nothing had been promoted onto the line"
        | ModelLineVacancy.Vacated key -> $"the current artifact '{key}' was retired and the line vacated"
        | ModelLineVacancy.RetiredOutsideLine key ->
            $"the current artifact '{key}' is retired and the line has recorded no promotion since"

/// What a line resolved to at an instant.
[<RequireQualifiedAccess>]
type ModelLineResolution =
    /// The artifact current at `asOf`, and the promotion that made it so.
    | Resolved of line: string * asOf: DateTimeOffset * artifactKey: string * promotion: ModelLineEntry
    /// No artifact was current at `asOf`, and why.
    | NoCurrentArtifact of line: string * asOf: DateTimeOffset * vacancy: ModelLineVacancy

[<RequireQualifiedAccess>]
module ModelLineResolution =

    /// The resolved artifact key, when there is one.
    let artifactKey (resolution: ModelLineResolution) : string option =
        match resolution with
        | ModelLineResolution.Resolved(_, _, key, _) -> Some key
        | ModelLineResolution.NoCurrentArtifact _ -> None

[<RequireQualifiedAccess>]
module ModelLine =

    /// The longest line name accepted.
    [<Literal>]
    let MaxNameLength = 128

    /// Why `name` cannot name a line, or `None` when it can. A name is
    /// ASCII letters, digits, `.`, `_` and `-`: it is cited in method
    /// identities and certificate references, where `@` and `:` separate
    /// fields and whitespace is not stable.
    let nameProblem (name: string) : string option =
        if String.IsNullOrEmpty name then
            Some "a line name cannot be empty"
        elif name.Length > MaxNameLength then
            Some $"a line name is at most {MaxNameLength} characters"
        elif
            name
            |> Seq.exists (fun c -> not (Char.IsAsciiLetterOrDigit c || c = '.' || c = '_' || c = '-'))
        then
            Some "a line name is ASCII letters, digits, '.', '_' and '-' only"
        else
            None

    /// The last entry recorded at or before `asOf`. Entries are ordered by
    /// sequence, so two entries at one instant resolve to the later one.
    let entryAt (asOf: DateTimeOffset) (line: ModelLine) : ModelLineEntry option =
        line.History |> List.filter (fun e -> e.RecordedAt <= asOf) |> List.tryLast

    /// What the line names at `asOf`, read from its history alone.
    let resolveAt (asOf: DateTimeOffset) (line: ModelLine) : ModelLineResolution =
        match entryAt asOf line with
        | None -> ModelLineResolution.NoCurrentArtifact(line.Name, asOf, ModelLineVacancy.NotYetPromoted)
        | Some entry when entry.Kind = ModelLineEntry.Vacated ->
            ModelLineResolution.NoCurrentArtifact(line.Name, asOf, ModelLineVacancy.Vacated entry.ArtifactKey)
        | Some entry -> ModelLineResolution.Resolved(line.Name, asOf, entry.ArtifactKey, entry)

    /// The artifact current now: the last entry, when it is a promotion.
    let current (line: ModelLine) : string option =
        match List.tryLast line.History with
        | Some entry when entry.Kind = ModelLineEntry.Promoted -> Some entry.ArtifactKey
        | _ -> None

    /// The promotions only, oldest first.
    let promotions (line: ModelLine) : ModelLineEntry list =
        line.History |> List.filter (fun e -> e.Kind = ModelLineEntry.Promoted)

    /// The sequences of every promotion of `artifactKey` onto the line,
    /// oldest first. What a line stated while that artifact was current is
    /// what it states again when a rollback promotes the artifact anew, so a
    /// read selecting by these sequences supersedes and restores without
    /// writing anything.
    let promotionsOf (artifactKey: string) (line: ModelLine) : int list =
        promotions line
        |> List.filter (fun e -> e.ArtifactKey = artifactKey)
        |> List.map _.Sequence

/// Why a line store refused an append or a read.
[<RequireQualifiedAccess>]
type ModelLineStoreError =
    /// The history is not the length the writer read: another entry landed
    /// first. Re-read and judge again.
    | HistoryMoved of expected: int * actual: int
    /// The entry's sequence is not the next position after `expected`.
    | InvalidEntry of reason: string
    | StorageFailure of reason: string

[<RequireQualifiedAccess>]
module ModelLineStoreError =

    let describe (error: ModelLineStoreError) : string =
        match error with
        | ModelLineStoreError.HistoryMoved(expected, actual) ->
            $"the line's history moved: expected {expected} entries, found {actual}"
        | ModelLineStoreError.InvalidEntry reason -> $"invalid line entry: {reason}"
        | ModelLineStoreError.StorageFailure reason -> $"model line storage failure: {reason}"

/// Where lines are kept. Append-only: there is no member that removes or
/// rewrites an entry.
type IModelLineStore =
    /// The line `name` in `scopeId`, or `None` when nothing was ever
    /// promoted onto it.
    abstract Get: scopeId: string * name: string -> Async<Result<ModelLine option, ModelLineStoreError>>

    /// Append `entry` to the line, which must hold exactly `expectedLength`
    /// entries now (`0` creates the line). `entry.Sequence` must be
    /// `expectedLength + 1`. Returns the line as stored.
    abstract Append:
        scopeId: string * name: string * expectedLength: int * entry: ModelLineEntry ->
            Async<Result<ModelLine, ModelLineStoreError>>

    /// Every line in `scopeId`, ordered by name (ordinal).
    abstract List: scopeId: string -> Async<ModelLine list>

module private ModelLineStoreChecks =

    let entryProblem (expectedLength: int) (entry: ModelLineEntry) : string option =
        if entry.Sequence <> expectedLength + 1 then
            Some $"entry sequence {entry.Sequence} is not position {expectedLength + 1}"
        elif entry.Kind <> ModelLineEntry.Promoted && entry.Kind <> ModelLineEntry.Vacated then
            Some $"unknown entry kind '{entry.Kind}'"
        elif String.IsNullOrEmpty entry.ArtifactKey then
            Some "an entry names an artifact"
        else
            None

    let describeDataObjectError (error: DataObjectError) : string =
        match error with
        | DataObjectError.NotFound -> "record not found"
        | DataObjectError.VersionNotFound v -> $"record version {v} not found"
        | DataObjectError.DeleteForbidden -> "record delete forbidden"
        | DataObjectError.PolicyMismatch _ -> "record versioning policy mismatch"
        | DataObjectError.StorageFailure m -> m

    let byName (lines: ModelLine list) =
        lines |> List.sortWith (fun a b -> String.CompareOrdinal(a.Name, b.Name))

/// The process-local line store. Lines live as long as the instance; for
/// tests and single-process tools.
type InMemoryModelLineStore() =
    let gate = obj ()
    let mutable lines: Map<string * string, ModelLine> = Map.empty

    interface IModelLineStore with
        member _.Get(scopeId, name) = async { return Ok(lock gate (fun () -> Map.tryFind (scopeId, name) lines)) }

        member _.Append(scopeId, name, expectedLength, entry) = async {
            return
                lock gate (fun () ->
                    let history =
                        Map.tryFind (scopeId, name) lines
                        |> Option.map _.History
                        |> Option.defaultValue []

                    if List.length history <> expectedLength then
                        Error(ModelLineStoreError.HistoryMoved(expectedLength, List.length history))
                    else
                        match ModelLineStoreChecks.entryProblem expectedLength entry with
                        | Some reason -> Error(ModelLineStoreError.InvalidEntry reason)
                        | None ->
                            let line = {
                                ScopeId = scopeId
                                Name = name
                                History = history @ [ entry ]
                            }

                            lines <- Map.add (scopeId, name) line lines
                            Ok line)
        }

        member _.List scopeId = async {
            return
                lock gate (fun () ->
                    lines
                    |> Map.toList
                    |> List.choose (fun ((s, _), line) -> if s = scopeId then Some line else None)
                    |> ModelLineStoreChecks.byName)
        }

/// The durable line store over `IDataObjectStore`: one strictly versioned
/// data object per line, each version carrying the whole history, appended
/// through a version claim. Over a store that claims atomically
/// (`ConditionalDataObjectStore.isAtomic`) two concurrent appends never both
/// land; over one that does not, the documented lost-update window of
/// `ConditionalDataObjectStore.saveIfVersion` applies.
type BlobModelLineStore(dataObjects: IDataObjectStore) =

    let objectId (name: string) =
        "modelline." + CanonicalFrame.digest [ "model-line"; name ]

    let read (scopeId: string) (name: string) : Async<Result<(int * ModelLine) option, ModelLineStoreError>> = async {
        match! dataObjects.Get(scopeId, objectId name) with
        | Error DataObjectError.NotFound -> return Ok None
        | Error e -> return Error(ModelLineStoreError.StorageFailure(ModelLineStoreChecks.describeDataObjectError e))
        | Ok(dobj, bytes) ->
            match SidecarStore.decode<ModelLine> bytes with
            | Ok line when line.Name = name && dobj.DataType = BlobModelLineStore.DataType ->
                return Ok(Some(dobj.Version, { line with ScopeId = scopeId }))
            | Ok _ ->
                return Error(ModelLineStoreError.StorageFailure $"the stored object for line '{name}' is not that line")
            | Error detail -> return Error(ModelLineStoreError.StorageFailure $"stored line is unreadable: {detail}")
    }

    /// The data type every line is saved under.
    static member DataType = "toolup.modelline"

    interface IModelLineStore with
        member _.Get(scopeId, name) = async {
            match! read scopeId name with
            | Ok found -> return Ok(found |> Option.map snd)
            | Error e -> return Error e
        }

        member _.Append(scopeId, name, expectedLength, entry) = async {
            match! read scopeId name with
            | Error e -> return Error e
            | Ok found ->
                let version, history =
                    match found with
                    | None -> 0, []
                    | Some(version, line) -> version, line.History

                if List.length history <> expectedLength then
                    return Error(ModelLineStoreError.HistoryMoved(expectedLength, List.length history))
                else
                    match ModelLineStoreChecks.entryProblem expectedLength entry with
                    | Some reason -> return Error(ModelLineStoreError.InvalidEntry reason)
                    | None ->
                        let line = {
                            ScopeId = scopeId
                            Name = name
                            History = history @ [ entry ]
                        }

                        match!
                            ConditionalDataObjectStore.saveIfVersion
                                dataObjects
                                scopeId
                                (objectId name)
                                (SidecarStore.encode line)
                                BlobModelLineStore.DataType
                                entry.AuthorId
                                (Map [ "modelline.name", name ])
                                StrictlyVersioned
                                version
                        with
                        | Ok _ -> return Ok line
                        | Error(ConditionalSaveError.VersionConflict _) ->
                            // Another append landed between the read and the
                            // claim; report the history as it now stands.
                            let! now = read scopeId name

                            let actual =
                                match now with
                                | Ok(Some(_, l)) -> List.length l.History
                                | _ -> expectedLength + 1

                            return Error(ModelLineStoreError.HistoryMoved(expectedLength, actual))
                        | Error(ConditionalSaveError.SaveFailed e) ->
                            return
                                Error(
                                    ModelLineStoreError.StorageFailure(ModelLineStoreChecks.describeDataObjectError e)
                                )
        }

        member _.List scopeId = async {
            let! objects = dataObjects.ListObjects scopeId

            let names =
                objects
                |> List.filter (fun o -> o.DataType = BlobModelLineStore.DataType)
                |> List.choose (fun o -> Map.tryFind "modelline.name" o.Metadata)
                |> List.distinct

            let! lines = names |> List.map (fun name -> read scopeId name) |> Async.Sequential

            return
                lines
                |> Array.toList
                |> List.choose (function
                    | Ok(Some(_, line)) -> Some line
                    | _ -> None)
                |> ModelLineStoreChecks.byName
        }

/// Why a line operation was refused.
[<RequireQualifiedAccess>]
type ModelLineRefusal =
    | InvalidLineName of name: string * reason: string
    | UnknownLine of name: string
    | UnknownArtifact of artifactKey: string
    /// Only an `Approved` artifact can be promoted onto a line.
    | ArtifactNotApproved of artifactKey: string * status: string
    /// The artifact is already the line's current artifact; a promotion
    /// that changes nothing is not recorded.
    | AlreadyCurrent of name: string * artifactKey: string
    /// The line has no current artifact to retire.
    | NoCurrentArtifact of name: string
    /// The author's declared grant does not admit the act.
    | InsufficientAuthority of name: string * author: string
    /// The transition seam refused the retirement.
    | TransitionRefused of ModelTransitionRefusal
    /// The line kept moving under every attempt to append.
    | Contended of name: string
    | StoreFailure of reason: string

[<RequireQualifiedAccess>]
module ModelLineRefusal =

    let describe (refusal: ModelLineRefusal) : string =
        match refusal with
        | ModelLineRefusal.InvalidLineName(name, reason) -> $"'{name}' cannot name a model line: {reason}"
        | ModelLineRefusal.UnknownLine name -> $"no model line '{name}' exists in this scope"
        | ModelLineRefusal.UnknownArtifact key -> $"no model artifact '{key}' exists in this scope"
        | ModelLineRefusal.ArtifactNotApproved(key, status) ->
            $"model artifact '{key}' is '{status}', and only an approved artifact can be promoted onto a line"
        | ModelLineRefusal.AlreadyCurrent(name, key) -> $"model artifact '{key}' is already current on line '{name}'"
        | ModelLineRefusal.NoCurrentArtifact name -> $"model line '{name}' has no current artifact"
        | ModelLineRefusal.InsufficientAuthority(name, author) ->
            $"'{author}' is not granted the authority to change model line '{name}'"
        | ModelLineRefusal.TransitionRefused refusal -> ModelTransitionRefusal.describe refusal
        | ModelLineRefusal.Contended name -> $"model line '{name}' kept moving; nothing was recorded"
        | ModelLineRefusal.StoreFailure reason -> reason

/// A request to promote `ArtifactKey` onto `Line`.
type ModelLinePromotion = {
    Line: string
    ArtifactKey: string
    Author: ModelTransitionAuthor
    Reason: string option
}

/// A request to retire `Line`'s current artifact and vacate the line.
type ModelLineRetirement = {
    Line: string
    Author: ModelTransitionAuthor
    Reason: string option
}

/// The substrate line operations run over.
type ModelLineDeps = {
    Registry: IModelRegistry
    Lines: IModelLineStore
    /// Where a retirement's attributed transition row is written.
    Audit: IAuditLog
    Now: unit -> DateTimeOffset
}

/// The model-line audit family: the kind the platform declares in the open
/// audit-event registry beside its own, and its codec.
[<RequireQualifiedAccess>]
module ModelLineAudit =

    /// The wire kind of `ModelLineChanged`.
    [<Literal>]
    let ModelLineChangedKind = "ModelLineChanged"

    /// `ModelLineChangedPayload.Act` of a promotion onto the line.
    [<Literal>]
    let Promoted = "promoted"

    /// `ModelLineChangedPayload.Act` of a retirement the line drove through
    /// the transition seam, vacating the line.
    [<Literal>]
    let Retired = "retired"

    /// `ModelLineChangedPayload.Act` of a vacancy recorded for an artifact
    /// already retired by another route.
    [<Literal>]
    let Vacated = "vacated"

    /// Every kind the family declares, registered under the platform.
    let kinds: AuditEventKindInfo list = [
        {
            Kind = ModelLineChangedKind
            Registrant = AuditEventRegistry.PlatformRegistrant
            Severity = Some AuditMedium
        }
    ]

    let private write (payload: ModelLineChangedPayload) : string =
        JsonSerializer.Serialize(payload, PlatformJson.options)

    let private read (json: string) : ModelLineChangedPayload =
        JsonSerializer.Deserialize<ModelLineChangedPayload>(json, PlatformJson.options)

    /// The family the platform registers in the composed audit-event
    /// registry beside its own kinds.
    let family: AuditEventFamily<ModelLineAuditEvent> = {
        Registrant = AuditEventRegistry.PlatformRegistrant
        Kinds = kinds
        Encode =
            function
            | ModelLineChanged p -> ModelLineChangedKind, write p
        Decode =
            fun kind payload ->
                match kind with
                | ModelLineChangedKind -> ModelLineChanged(read payload)
                | other -> failwithf "not a model-line audit kind: %s" other
    }

    /// The `AuditEvent` a line change is recorded as.
    let event (payload: ModelLineChangedPayload) : AuditEvent =
        AuditEventFamily.event family (ModelLineChanged payload)

    /// The line change an `AuditEvent` carries, if it carries one.
    let tryRead (audit: AuditEvent) : ModelLineChangedPayload option =
        AuditEventFamily.tryRead family audit
        |> Option.map (function
            | ModelLineChanged p -> p)

    /// The row for `entry`, which `act` appended to `line` in `scopeId` while
    /// the line named `previous` as current. `declaredBy` names who declared
    /// the policy when the author is one.
    let payload
        (scopeId: string)
        (line: string)
        (act: string)
        (previous: string option)
        (author: ModelTransitionAuthor)
        (declaredBy: string option)
        (entry: ModelLineEntry)
        : ModelLineChangedPayload =
        let policyId =
            match author with
            | ModelTransitionAuthor.PolicyVerdict policyId -> Some policyId
            | ModelTransitionAuthor.LocalUser _
            | ModelTransitionAuthor.PeerActor _ -> None

        {
            ScopeId = scopeId
            Line = line
            Act = act
            ArtifactKey = entry.ArtifactKey
            PreviousArtifactKey = previous
            Sequence = entry.Sequence
            AuthorKind = entry.AuthorKind
            AuthorId = entry.AuthorId
            Channel = entry.Channel
            PolicyId = policyId
            DeclaredBy = if policyId.IsSome then declaredBy else None
            Reason = entry.Reason
        }

/// Promote, retire and resolve.
[<RequireQualifiedAccess>]
module ModelLines =

    /// Appends a contended line attempts before it reports `Contended`.
    [<Literal>]
    let MaxAppendAttempts = 8

    let private entry
        (deps: ModelLineDeps)
        (sequence: int)
        (kind: string)
        (artifactKey: string)
        (author: ModelTransitionAuthor)
        (reason: string option)
        : ModelLineEntry =
        {
            Sequence = sequence
            Kind = kind
            ArtifactKey = artifactKey
            AuthorKind = ModelTransitionAuthor.kind author
            AuthorId = ModelTransitionAuthor.id author
            Channel = ModelTransitionChannel.label (ModelTransitionAuthor.channel author)
            Reason = reason |> Option.defaultValue ""
            RecordedAt = deps.Now()
        }

    let private read (deps: ModelLineDeps) (scopeId: string) (name: string) = async {
        match! deps.Lines.Get(scopeId, name) with
        | Ok line -> return Ok line
        | Error e -> return Error(ModelLineRefusal.StoreFailure(ModelLineStoreError.describe e))
    }

    /// Judge against the history as read, append, and re-judge when another
    /// entry landed first. The judge answers the act (`ModelLineAudit.Promoted`
    /// and the rest) beside the entry; once the entry lands, its audit row is
    /// written under the composed audit failure policy.
    let private appendJudged
        (deps: ModelLineDeps)
        (scopeId: string)
        (name: string)
        (author: ModelTransitionAuthor)
        (declaredBy: string option)
        (judge: ModelLine option -> Async<Result<string * (int -> ModelLineEntry), ModelLineRefusal>>)
        : Async<Result<ModelLine, ModelLineRefusal>> =
        let rec attempt remaining = async {
            match! read deps scopeId name with
            | Error refusal -> return Error refusal
            | Ok line ->
                match! judge line with
                | Error refusal -> return Error refusal
                | Ok(act, makeEntry) ->
                    let length = line |> Option.map (_.History >> List.length) |> Option.defaultValue 0
                    let appended = makeEntry (length + 1)

                    match! deps.Lines.Append(scopeId, name, length, appended) with
                    | Ok stored ->
                        let previous = line |> Option.bind ModelLine.current

                        do!
                            deps.Audit.Record(
                                AuditScope.shard scopeId,
                                AuditSubject.system "ModelLine",
                                ModelLineAudit.event (
                                    ModelLineAudit.payload scopeId name act previous author declaredBy appended
                                )
                            )
                            |> AuditRow.orRefuse

                        return Ok stored
                    | Error(ModelLineStoreError.HistoryMoved _) when remaining > 1 -> return! attempt (remaining - 1)
                    | Error(ModelLineStoreError.HistoryMoved _) -> return Error(ModelLineRefusal.Contended name)
                    | Error e -> return Error(ModelLineRefusal.StoreFailure(ModelLineStoreError.describe e))
        }

        match ModelLine.nameProblem name with
        | Some reason -> async { return Error(ModelLineRefusal.InvalidLineName(name, reason)) }
        | None -> attempt MaxAppendAttempts

    let private promoteDeclared
        (deps: ModelLineDeps)
        (scopeId: string)
        (authority: ModelTransitionAuthority)
        (declaredBy: string option)
        (request: ModelLinePromotion)
        : Async<Result<ModelLine, ModelLineRefusal>> =
        appendJudged deps scopeId request.Line request.Author declaredBy (fun line -> async {
            if not (ModelTransitionAuthority.admits ModelArtifactStatus.Approved authority) then
                return
                    Error(
                        ModelLineRefusal.InsufficientAuthority(request.Line, ModelTransitionAuthor.id request.Author)
                    )
            else
                match! deps.Registry.Get(scopeId, request.ArtifactKey) with
                | Error ModelRegistryError.NotFound ->
                    return Error(ModelLineRefusal.UnknownArtifact request.ArtifactKey)
                | Error e -> return Error(ModelLineRefusal.StoreFailure(ModelRegistryError.describe e))
                | Ok artifact when artifact.Status <> ModelArtifactStatus.Approved ->
                    return
                        Error(
                            ModelLineRefusal.ArtifactNotApproved(
                                request.ArtifactKey,
                                ModelArtifactStatus.name artifact.Status
                            )
                        )
                | Ok _ when (line |> Option.bind ModelLine.current) = Some request.ArtifactKey ->
                    return Error(ModelLineRefusal.AlreadyCurrent(request.Line, request.ArtifactKey))
                | Ok _ ->
                    return
                        Ok(
                            ModelLineAudit.Promoted,
                            fun sequence ->
                                entry
                                    deps
                                    sequence
                                    ModelLineEntry.Promoted
                                    request.ArtifactKey
                                    request.Author
                                    request.Reason
                        )
        })

    /// Promote an approved artifact onto a line, creating the line on its
    /// first promotion. `authority` is the author's declared grant, resolved
    /// by the caller exactly as for `ModelTransition.invoke`; it must admit
    /// `Approved`. Promoting an artifact the line named before is a rollback,
    /// recorded like any other promotion.
    let promote
        (deps: ModelLineDeps)
        (scopeId: string)
        (authority: ModelTransitionAuthority)
        (request: ModelLinePromotion)
        : Async<Result<ModelLine, ModelLineRefusal>> =
        promoteDeclared deps scopeId authority None request

    /// `promote`, for a promotion a policy makes: `request.Author` is the
    /// policy's `PolicyVerdict`, and `declaredBy` names who declared the
    /// policy, so the line's audit row names both.
    let promoteByPolicy
        (deps: ModelLineDeps)
        (scopeId: string)
        (authority: ModelTransitionAuthority)
        (declaredBy: string)
        (request: ModelLinePromotion)
        : Async<Result<ModelLine, ModelLineRefusal>> =
        promoteDeclared deps scopeId authority (Some declaredBy) request

    /// Retire the line's current artifact through the transition seam and
    /// record the vacancy, so the line states it has no current artifact.
    /// The retirement is judged by the seam with the same grant; a refused
    /// retirement records nothing on the line.
    let retire
        (deps: ModelLineDeps)
        (scopeId: string)
        (authority: ModelTransitionAuthority)
        (request: ModelLineRetirement)
        : Async<Result<ModelLine, ModelLineRefusal>> =
        let transitionDeps: ModelTransitionDeps = {
            Registry = deps.Registry
            Audit = deps.Audit
            Now = deps.Now
        }

        // Whether this call drove the retirement, so an attempt that retired
        // the artifact and then lost the append race is still recorded as a
        // retirement, not as a vacancy for an artifact retired elsewhere.
        let retiredHere = ref false

        appendJudged deps scopeId request.Line request.Author None (fun line -> async {
            match line with
            | None -> return Error(ModelLineRefusal.UnknownLine request.Line)
            | Some line ->
                match ModelLine.current line with
                | None -> return Error(ModelLineRefusal.NoCurrentArtifact request.Line)
                | Some key ->
                    let vacancy sequence =
                        entry deps sequence ModelLineEntry.Vacated key request.Author request.Reason

                    match! deps.Registry.Get(scopeId, key) with
                    | Ok artifact when artifact.Status = ModelArtifactStatus.Retired ->
                        // Already retired (by another route, or by an attempt
                        // whose append lost a race): only the vacancy is owed.
                        let act =
                            if retiredHere.Value then
                                ModelLineAudit.Retired
                            else
                                ModelLineAudit.Vacated

                        return Ok(act, vacancy)
                    | _ ->
                        match!
                            ModelTransition.invoke transitionDeps scopeId authority {
                                ArtifactKey = key
                                Target = ModelArtifactStatus.Retired
                                Author = request.Author
                                Rationale = request.Reason
                            }
                        with
                        | Error refusal -> return Error(ModelLineRefusal.TransitionRefused refusal)
                        | Ok _ ->
                            retiredHere.Value <- true
                            return Ok(ModelLineAudit.Retired, vacancy)
        })

    /// What `name` resolved to at `asOf`. The history answers; when the
    /// answer is the line's latest promotion and the registry now holds that
    /// artifact `Retired`, the line is stated vacant rather than resolved, so
    /// a line never hands out a retired artifact as current.
    let resolve
        (deps: ModelLineDeps)
        (scopeId: string)
        (name: string)
        (asOf: DateTimeOffset)
        : Async<Result<ModelLineResolution, ModelLineRefusal>> =
        async {
            match ModelLine.nameProblem name with
            | Some reason -> return Error(ModelLineRefusal.InvalidLineName(name, reason))
            | None ->
                match! read deps scopeId name with
                | Error refusal -> return Error refusal
                | Ok None -> return Error(ModelLineRefusal.UnknownLine name)
                | Ok(Some line) ->
                    match ModelLine.resolveAt asOf line with
                    | ModelLineResolution.Resolved(_, _, key, promotion) as resolved when
                        Some promotion = List.tryLast line.History
                        ->
                        match! deps.Registry.Get(scopeId, key) with
                        | Ok artifact when artifact.Status = ModelArtifactStatus.Retired ->
                            return
                                Ok(
                                    ModelLineResolution.NoCurrentArtifact(
                                        name,
                                        asOf,
                                        ModelLineVacancy.RetiredOutsideLine key
                                    )
                                )
                        | _ -> return Ok resolved
                    | resolution -> return Ok resolution
        }