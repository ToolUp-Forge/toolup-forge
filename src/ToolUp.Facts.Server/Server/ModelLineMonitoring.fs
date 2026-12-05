// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

namespace ToolUp.Facts

open System
open System.Globalization
open ToolUp.Platform
open ToolUp.Platform.Infra
open ToolUp.Platform.Audit.AuditLog

// ─── A model line monitored, and suspended when it stops working ─────────
//
// A live model can stop being trustworthy while still producing numbers. A
// deployment declares a MONITOR per model line: the series it watches, the
// trailing window, and the band the line's rolling accuracy must stay
// inside. Each ASSESSMENT (`ModelLineAccuracy.assess`) keeps the line's
// forecast of every watched series as facts, measures the forecasts kept in
// the window against the actuals that landed, and records what it found:
//
//   - the rolling accuracy: the mean absolute error, in the line's display
//     units, over every landed pair in the window, judged against the band
//     once at least `MinimumPaired` pairs have landed;
//   - the line's staleness: how old the data of its current artifact are,
//     under the staleness limit of the line's refresh policy, where one is
//     declared (`ModelLineRefresh.freshness`);
//   - the flag: an accuracy breach flags the line, and the flag stays until
//     a person clears it (`ModelLineMonitoring.clear`) or, where the monitor
//     declares it, an assessment finds the accuracy back inside the band.
//
// The assessment is the line's evaluation record: it names the artifact in
// force, the window, every forecast and actual fact it paired and the
// error, so it is re-derived from the fact base by reading the same facts.
//
// A flagged or stale line is SUSPENDED (`ModelLineMonitoring.status`): a
// model-backed forecast from it is refused at every surface that publishes
// beyond the conversation, naming the reason and its date, and admitted in
// the conversation with the warning stated beside it. Staleness is judged
// against the clock at every read, so a line goes stale without an
// assessment; a refresh that moves the line ends the staleness the last
// assessment measured.
//
// The two acts that change whether a line is suspended for its accuracy
// reach the audit log as kinds of the facts companion: the monitor's
// assessment that flags the line (`ModelLineSuspended`, attributed to the
// monitor as a system emitter) and a person's clearance (`ModelLineCleared`,
// attributed to the person). Each row is written before its record, so a
// refused row leaves the line as it was.
//
// Six portability rules (GP 12): identity by value (line names, record ids
// over their content); async at every boundary; the monitor and every record
// are data; stateless between calls, with every read from the stores;
// ordering only within one line; the instants are the caller's clock,
// recorded.

/// How a line's accuracy flag clears.
[<RequireQualifiedAccess>]
type ModelLineClearance =
    /// Only a person's act clears it (`ModelLineMonitoring.clear`).
    | ByPerson
    /// A person's act, or an assessment finding the rolling accuracy back
    /// inside the band.
    | ByPersonOrRecovery

/// What a deployment monitors one model line by.
type ModelLineMonitor = {
    /// The model line, as the `forecast_with_model` allowlist names it.
    Line: string
    /// The series watched: each is forecast and kept at every assessment,
    /// and its kept forecasts are measured.
    Series: ForecastSeries list
    /// How many periods ahead each assessment's forecast reaches: 1 to the
    /// line's maximum horizon.
    Horizon: int
    /// The trailing window: the forecasts kept in the `Window` before an
    /// assessment are the ones it measures.
    Window: TimeSpan
    /// The most the rolling mean absolute error may be, in the line's
    /// display units.
    Band: decimal
    /// The fewest landed pairs the window must hold before the accuracy is
    /// judged at all.
    MinimumPaired: int
    Clearance: ModelLineClearance
}

/// What an assessment found of the line's rolling accuracy.
[<RequireQualifiedAccess>]
type ModelLineAccuracyVerdict =
    /// Fewer than the monitor's minimum of landed pairs: nothing is judged.
    | Insufficient
    | InsideBand
    | OutsideBand

/// One kept forecast in an assessment's window and the actual that landed
/// for its period.
type ModelLineAccuracyPair = {
    /// The series' subject, rendered.
    Subject: string
    /// The period's label in the line's grain.
    Period: string
    ForecastFactId: string
    ActualFactId: string
    /// The absolute error in the line's display units, exactly.
    Error: decimal
}

/// One assessment of one line: what was kept, what was measured, and the
/// flag it leaves. The evaluation record of the artifact it names.
type ModelLineAssessment = {
    /// Deterministic over `(scope, line, assessed at)`.
    RecordId: string
    ScopeId: string
    Line: string
    /// The line's current artifact, and the sequence of the entry that made
    /// it current; `None` when the line names none.
    ArtifactKey: string option
    Promotion: int option
    AssessedAt: DateTimeOffset
    /// The window: forecasts kept from here to `AssessedAt`.
    WindowFrom: DateTimeOffset
    Band: decimal
    MinimumPaired: int
    /// Every landed pair in the window, by the artifact in force.
    Pairs: ModelLineAccuracyPair list
    /// The mean absolute error over the pairs, rounded at the line's places;
    /// `None` when none landed.
    Error: decimal option
    Accuracy: ModelLineAccuracyVerdict
    /// When the current artifact's data were read; `None` when unknown.
    DataAsOf: DateTimeOffset option
    /// The line's refresh policy's staleness limit; `None`: none declared.
    StalenessLimit: TimeSpan option
    /// Past the limit at `AssessedAt`.
    Stale: bool
    /// The accuracy flag this assessment leaves: since when the line has
    /// been outside its band. `None`: not flagged.
    FlaggedSince: DateTimeOffset option
    /// The forecast facts this assessment kept.
    Kept: string list
    /// Why a watched series was not forecast this time, one line each.
    Notes: string list
}

/// A person's act clearing a line's accuracy flag.
type ModelLineClearanceRecord = {
    /// Deterministic over `(scope, line, person, cleared at)`.
    RecordId: string
    ScopeId: string
    Line: string
    ClearedBy: string
    Reason: string
    ClearedAt: DateTimeOffset
}

/// Why a line is suspended.
[<RequireQualifiedAccess>]
type ModelLineSuspension =
    /// The rolling accuracy breached the band at `since`, and no person or
    /// recovery has cleared it. The assessments hold the errors.
    | AccuracyOutsideBand of since: DateTimeOffset
    /// The current artifact's data are older than the staleness limit.
    | Stale of lastRefreshed: DateTimeOffset option

[<RequireQualifiedAccess>]
module ModelLineSuspension =

    let private date (t: DateTimeOffset) =
        t.UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)

    /// The reason, with its date: `accuracy outside band since 2026-08-03`,
    /// `model last refreshed 2026-07-01`.
    let describe (suspension: ModelLineSuspension) : string =
        match suspension with
        | ModelLineSuspension.AccuracyOutsideBand since -> sprintf "accuracy outside band since %s" (date since)
        | ModelLineSuspension.Stale(Some at) -> sprintf "model last refreshed %s" (date at)
        | ModelLineSuspension.Stale None -> "model last refreshed at an unknown date"

    /// The policy a refusal at a publishing surface names:
    /// `model-line-suspended:<line>: <reason>; <reason>`.
    let policyRef (line: string) (suspensions: ModelLineSuspension list) : string =
        sprintf "model-line-suspended:%s: %s" line (suspensions |> List.map describe |> String.concat "; ")

    /// The warning a conversation states beside the forecast.
    let warning (line: string) (suspensions: ModelLineSuspension list) : string =
        sprintf
            "warning: model line '%s' is suspended from published reports: %s"
            line
            (suspensions |> List.map describe |> String.concat "; ")

/// The audit row of a monitor suspending a line: the assessment that first
/// found its rolling accuracy outside the band.
type ModelLineSuspendedPayload = {
    ScopeId: string
    Line: string
    /// The monitor that suspended the line: the principal its assessments
    /// run as.
    Monitor: string
    /// The assessment that read the breach (`ModelLineAssessment.RecordId`).
    AssessmentId: string
    /// The artifact the line named, and its promotion, when it named one.
    ArtifactKey: string option
    Promotion: int option
    /// The breach read: the rolling mean absolute error, the band it is
    /// outside, and how many landed pairs it was measured over.
    Error: decimal option
    Band: decimal
    Paired: int
    SuspendedAt: DateTimeOffset
}

/// The audit row of a person clearing a line's accuracy flag.
type ModelLineClearedPayload = {
    ScopeId: string
    Line: string
    ClearedBy: string
    Reason: string
    /// The clearance record (`ModelLineClearanceRecord.RecordId`).
    ClearanceId: string
    ClearedAt: DateTimeOffset
}

/// The model-line monitoring audit events: kinds of the open registry that
/// the facts companion declares.
type ModelLineMonitoringAuditEvent =
    /// A monitor's assessment found the line's accuracy outside its band,
    /// and the line is suspended from published use.
    | ModelLineSuspended of ModelLineSuspendedPayload
    /// A person cleared the line's accuracy flag.
    | ModelLineCleared of ModelLineClearedPayload

/// The model-line monitoring audit family: its kinds and its codec.
[<RequireQualifiedAccess>]
module ModelLineMonitoringAudit =

    [<Literal>]
    let SuspendedKind = "ModelLineSuspended"

    [<Literal>]
    let ClearedKind = "ModelLineCleared"

    let private kind name : AuditEventKindInfo = {
        Kind = name
        Registrant = FactsAuditEvents.FactsAuditEvent.Registrant
        Severity = Some AuditMedium
    }

    /// The family the facts companion registers beside its own.
    let family: AuditEventFamily<ModelLineMonitoringAuditEvent> = {
        Registrant = FactsAuditEvents.FactsAuditEvent.Registrant
        Kinds = [ kind SuspendedKind; kind ClearedKind ]
        Encode =
            function
            | ModelLineSuspended p -> SuspendedKind, AuditPayloadJson.write p
            | ModelLineCleared p -> ClearedKind, AuditPayloadJson.write p
        Decode =
            fun kind payload ->
                match kind with
                | SuspendedKind -> ModelLineSuspended(AuditPayloadJson.read payload)
                | ClearedKind -> ModelLineCleared(AuditPayloadJson.read payload)
                | other -> failwithf "not a model-line monitoring audit kind: %s" other
    }

    /// The `AuditEvent` one of these events is recorded as.
    let event (value: ModelLineMonitoringAuditEvent) : AuditEvent = AuditEventFamily.event family value

    /// The event an `AuditEvent` carries, if it carries one of these.
    let tryRead (audit: AuditEvent) : ModelLineMonitoringAuditEvent option = AuditEventFamily.tryRead family audit

/// The line monitoring's records and the suspension they amount to.
[<RequireQualifiedAccess>]
module ModelLineMonitoring =

    [<Literal>]
    let AssessmentDataType = "toolup.modellineassessment"

    [<Literal>]
    let ClearanceDataType = "toolup.modellineclearance"

    [<Literal>]
    let LineKey = "monitor.line"

    let private assessments (dataObjects: IDataObjectStore) =
        SidecarStore<ModelLineAssessment>(dataObjects, SidecarStore.json AssessmentDataType Versioned [ LineKey ])

    let private clearances (dataObjects: IDataObjectStore) =
        SidecarStore<ModelLineClearanceRecord>(dataObjects, SidecarStore.json ClearanceDataType Versioned [ LineKey ])

    /// What is wrong with a set of monitors. Empty when they compose.
    let malformed (monitors: ModelLineMonitor list) : string list = [
        for monitor in monitors do
            let line = monitor.Line

            match ModelLine.nameProblem line with
            | Some reason -> sprintf "'%s' cannot name a model line: %s" line reason
            | None -> ()

            if List.isEmpty monitor.Series then
                sprintf "the monitor of line '%s' watches no series" line

            if monitor.Horizon < 1 then
                sprintf
                    "the monitor of line '%s' forecasts %d periods ahead; a horizon is 1 or more"
                    line
                    monitor.Horizon

            if monitor.Window <= TimeSpan.Zero then
                sprintf "the monitor of line '%s' declares a window that is not positive" line

            if monitor.Band < 0m then
                sprintf "the monitor of line '%s' declares a negative band" line

            if monitor.MinimumPaired < 1 then
                sprintf "the monitor of line '%s' judges on %d pairs; at least 1 is needed" line monitor.MinimumPaired

        for line, count in monitors |> List.countBy _.Line do
            if count > 1 then
                sprintf "line '%s' is monitored %d times" line count
    ]

    /// The record id of one line's assessment at one instant.
    let assessmentId (scopeId: string) (line: string) (at: DateTimeOffset) : string =
        Sha256.hexOfUtf8 (sprintf "assessment|scope=%s|line=%s|at=%d" scopeId line at.UtcTicks)

    /// Every stored assessment of `line`, oldest first.
    let history (dataObjects: IDataObjectStore) (scopeId: string) (line: string) : Async<ModelLineAssessment list> = async {
        let! found = (assessments dataObjects).QueryBy(scopeId, LineKey, line)
        return found |> List.filter (fun r -> r.Line = line) |> List.sortBy _.AssessedAt
    }

    /// Every person's clearance of `line`, oldest first.
    let clearancesOf
        (dataObjects: IDataObjectStore)
        (scopeId: string)
        (line: string)
        : Async<ModelLineClearanceRecord list> =
        async {
            let! found = (clearances dataObjects).QueryBy(scopeId, LineKey, line)
            return found |> List.filter (fun r -> r.Line = line) |> List.sortBy _.ClearedAt
        }

    /// The accuracy flag in force before an assessment at `at`: the latest
    /// earlier assessment's, unless a person cleared it at or after that
    /// assessment.
    let private flagBefore
        (previous: ModelLineAssessment option)
        (cleared: ModelLineClearanceRecord list)
        : DateTimeOffset option =
        match previous with
        | None -> None
        | Some p ->
            match p.FlaggedSince with
            | Some _ when cleared |> List.exists (fun c -> c.ClearedAt >= p.AssessedAt) -> None
            | flag -> flag

    /// The flag an assessment leaves, given the flag before it, its accuracy
    /// verdict, the monitor's clearance and the assessment's instant.
    let judge
        (clearance: ModelLineClearance)
        (before: DateTimeOffset option)
        (verdict: ModelLineAccuracyVerdict)
        (at: DateTimeOffset)
        : DateTimeOffset option =
        match verdict, before with
        | ModelLineAccuracyVerdict.OutsideBand, Some since -> Some since
        | ModelLineAccuracyVerdict.OutsideBand, None -> Some at
        | ModelLineAccuracyVerdict.InsideBand, Some _ when clearance = ModelLineClearance.ByPersonOrRecovery -> None
        | _, flag -> flag

    /// The flag in force before an assessment of `line`, read from its
    /// stored records.
    let flagInForce (dataObjects: IDataObjectStore) (scopeId: string) (line: string) : Async<DateTimeOffset option> = async {
        let! past = history dataObjects scopeId line
        let! cleared = clearancesOf dataObjects scopeId line
        return flagBefore (List.tryLast past) cleared
    }

    /// Write `row` before the act it records, so an act whose row is refused
    /// by the composed audit failure policy is not stored at all. A store
    /// failure after the row is written leaves a row naming a record that
    /// was not kept; the act's result says it failed, and the row's record
    /// id finds nothing.
    let private auditedSave
        (audit: IAuditLog)
        (scopeId: string)
        (actor: AuditSubject)
        (row: ModelLineMonitoringAuditEvent option)
        (save: unit -> Async<Result<'T, string>>)
        : Async<Result<'T, string>> =
        async {
            match row with
            | None -> return! save ()
            | Some row ->
                match! AuditRow.emit audit (AuditScope.shard scopeId) actor (ModelLineMonitoringAudit.event row) with
                | Error e -> return Error(sprintf "the audit row could not be written: %s" (AuditWriteError.describe e))
                | Ok() -> return! save ()
        }

    /// Store `assessment`, written by `actor`. An assessment that flags the
    /// line afresh — its accuracy outside the band, with no flag in force
    /// before it — is the monitor suspending the line, and writes one
    /// `ModelLineSuspended` audit row before it is stored.
    let record
        (dataObjects: IDataObjectStore)
        (audit: IAuditLog)
        (actor: string)
        (assessment: ModelLineAssessment)
        : Async<Result<ModelLineAssessment, string>> =
        let suspension =
            match assessment.FlaggedSince with
            | Some since when since = assessment.AssessedAt ->
                Some(
                    ModelLineSuspended {
                        ScopeId = assessment.ScopeId
                        Line = assessment.Line
                        Monitor = actor
                        AssessmentId = assessment.RecordId
                        ArtifactKey = assessment.ArtifactKey
                        Promotion = assessment.Promotion
                        Error = assessment.Error
                        Band = assessment.Band
                        Paired = List.length assessment.Pairs
                        SuspendedAt = assessment.AssessedAt
                    }
                )
            | _ -> None

        auditedSave audit assessment.ScopeId (AuditSubject.system actor) suspension (fun () -> async {
            match!
                (assessments dataObjects)
                    .Save(
                        assessment.ScopeId,
                        assessment.RecordId,
                        SidecarStore.encode assessment,
                        actor,
                        Map [ LineKey, assessment.Line ]
                    )
            with
            | Ok _ -> return Ok assessment
            | Error e -> return Error(sprintf "the assessment could not be stored: %A" e)
        })

    /// A person's act clearing `line`'s accuracy flag at `now`, with the
    /// reason. A clearance names a person and a reason, or it is refused;
    /// one that is not refused writes one `ModelLineCleared` audit row,
    /// attributed to the person, before it is stored.
    let clear
        (dataObjects: IDataObjectStore)
        (audit: IAuditLog)
        (scopeId: string)
        (line: string)
        (person: string)
        (reason: string)
        (now: DateTimeOffset)
        : Async<Result<ModelLineClearanceRecord, string>> =
        async {
            if String.IsNullOrWhiteSpace person then
                return Error "a clearance names the person who made it"
            elif String.IsNullOrWhiteSpace reason then
                return Error "a clearance states its reason"
            else
                let cleared = {
                    RecordId =
                        Sha256.hexOfUtf8 (
                            sprintf "clearance|scope=%s|line=%s|by=%s|at=%d" scopeId line person now.UtcTicks
                        )
                    ScopeId = scopeId
                    Line = line
                    ClearedBy = person
                    Reason = reason
                    ClearedAt = now
                }

                let row =
                    ModelLineCleared {
                        ScopeId = scopeId
                        Line = line
                        ClearedBy = person
                        Reason = reason
                        ClearanceId = cleared.RecordId
                        ClearedAt = now
                    }

                return!
                    auditedSave audit scopeId (AuditSubject.UserAudit(UserId person)) (Some row) (fun () -> async {
                        match!
                            (clearances dataObjects)
                                .Save(
                                    scopeId,
                                    cleared.RecordId,
                                    SidecarStore.encode cleared,
                                    person,
                                    Map [ LineKey, line ]
                                )
                        with
                        | Ok _ -> return Ok cleared
                        | Error e -> return Error(sprintf "the clearance could not be stored: %A" e)
                    })
        }

    /// Why `line` is suspended at `now`, read from its records, for a
    /// forecast scored with the line entry `promotion`: empty when it is not.
    /// The accuracy flag holds until cleared; staleness is judged against
    /// `now`, and only while the line still names the artifact its latest
    /// assessment measured.
    let status
        (dataObjects: IDataObjectStore)
        (scopeId: string)
        (line: string)
        (promotion: int)
        (now: DateTimeOffset)
        : Async<ModelLineSuspension list> =
        async {
            let! past = history dataObjects scopeId line

            match List.tryLast past with
            | None -> return []
            | Some latest ->
                let! cleared = clearancesOf dataObjects scopeId line

                let clearedSince =
                    cleared |> List.exists (fun c -> c.ClearedAt >= latest.AssessedAt)

                return [
                    match latest.FlaggedSince with
                    | Some since when not clearedSince -> ModelLineSuspension.AccuracyOutsideBand since
                    | _ -> ()

                    match latest.StalenessLimit with
                    | Some limit when latest.Promotion = Some promotion ->
                        match latest.DataAsOf with
                        | Some asOf when now - asOf > limit -> ModelLineSuspension.Stale(Some asOf)
                        | None -> ModelLineSuspension.Stale None
                        | Some _ -> ()
                    | _ -> ()
                ]
        }