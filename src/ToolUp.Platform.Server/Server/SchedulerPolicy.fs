/// The scheduling policy every `IJobScheduler` implementation shares.
///
/// An implementation of `IJobScheduler` has two halves. POLICY is what the
/// interface promises whatever runs the jobs: the `Schedule` validation chain
/// and its idempotency, the synthesis of a `JobDefinition` from a
/// `JobRegistration`, what a status transition writes, and which jobs a
/// manual fire or an event may dispatch. PROJECTION is the implementation's
/// own: a tick loop and a lease for the in-process default, Quartz job
/// details and triggers for the Quartz companion. This module is the policy
/// half, written once over `IJobStore`, so two schedulers cannot disagree
/// about it; each implementation keeps only its projection.
module ToolUp.Platform.Jobs.SchedulerPolicy

open System
open ToolUp.Platform

/// `NextRunAt` for a trigger, after `after`: the next cron occurrence, read
/// in the trigger's zone when it names one, or `None` for an `OnEvent` /
/// `Manual` job, which has no schedulable advance time. Computed with
/// forge's own cron parser on every implementation, because `NextRunAt` is a
/// field of the SHARED definition that an admin UI renders and
/// `IJobStore.DueJobs` selects on.
let computeNextRunAt (trigger: Trigger) (after: DateTime) : DateTime option =
    match Trigger.tryCron trigger with
    | Some(expression, timeZone) ->
        match CronExpression.tryParseIn expression timeZone with
        | Ok(cron, None) -> CronExpression.nextRunAfter cron after
        | Ok(cron, Some zone) -> CronExpression.nextRunAfterIn zone cron after
        | Error _ -> None
    | None -> None

/// Is the minute `at` (UTC) one of a cron trigger's occurrences under
/// `computeNextRunAt`'s rule? A backend that computes a zoned trigger's fire
/// times itself asks this before it dispatches, so it fires at the
/// occurrences this rule names and no others. Always `false` for an event or
/// manual trigger.
let firesAt (trigger: Trigger) (at: DateTime) : bool =
    let minute =
        DateTime(at.Year, at.Month, at.Day, at.Hour, at.Minute, 0, DateTimeKind.Utc)

    computeNextRunAt trigger (minute.AddMinutes -1.0)
    |> Option.exists (fun next -> DateTime.SpecifyKind(next, DateTimeKind.Utc) = minute)

/// Is `job` still due for the tick at `tickAt`? The predicate
/// `IJobStore.DueJobs` selects on (`NextRunAt <= now`), so a job this answers
/// `false` for would not be in a fresh `DueJobs` listing at that instant.
/// `None` is never due.
let stillDueAt (tickAt: DateTime) (job: JobDefinition) : bool =
    match job.NextRunAt with
    | Some next -> next <= tickAt
    | None -> false

/// The `Schedule` validation chain, first failure wins: the cron expression
/// parses and any zone it names is a known IANA zone, the handler is
/// registered, the precision is supported.
///
/// `Second` is rejected by every implementation, and that is a statement
/// about the TRIGGER VOCABULARY: a cron trigger is five-field crontab,
/// whose finest granularity is one minute, so there is no way to ask for a
/// sub-minute schedule through this interface (portability rule 6).
let validate (isRegistered: string -> bool) (registration: JobRegistration) : Result<unit, ScheduleError> =
    let cronCheck =
        match Trigger.tryCron registration.Trigger with
        | Some(expression, timeZone) ->
            match CronExpression.tryParseIn expression timeZone with
            | Ok _ -> Ok()
            | Error reason -> Error(InvalidCron(expression, reason))
        | None -> Ok()

    match cronCheck with
    | Error e -> Error e
    | Ok() ->
        if not (isRegistered registration.Handler) then
            Error(HandlerNotRegistered registration.Handler)
        elif registration.Precision = Second then
            Error(PrecisionUnsupported(Second, [ Minute ]))
        else
            Ok()

/// The definition a registration becomes under `jobId` at `now`: `Active`,
/// with no run history and `NextRunAt` computed from its trigger.
let definitionFor (jobId: JobId) (registration: JobRegistration) (now: DateTime) : JobDefinition = {
    JobId = jobId
    ScopeId = registration.ScopeId
    Handler = registration.Handler
    Payload = registration.Payload
    Trigger = registration.Trigger
    Idempotency = registration.Idempotency
    RetryPolicy = registration.RetryPolicy
    ShardKey = registration.ShardKey
    Precision = registration.Precision
    Status = Active
    CreatedAt = now
    CreatedBy = registration.CreatedBy
    NextRunAt = computeNextRunAt registration.Trigger now
    LastRunAt = None
    LastRunStatus = None
    LastRunError = None
    ConsecutiveFailures = 0
    Tags = registration.Tags
    LastRunWarning = None
}

/// Persist a new job under `jobId`, then `announce` it (the in-process
/// scheduler writes its `JobScheduled` event; an implementation with no event
/// store announces nothing). A store failure is `StorageFailure`.
let persistNew
    (store: IJobStore)
    (announce: JobDefinition -> Async<unit>)
    (jobId: JobId)
    (registration: JobRegistration)
    : Async<Result<ScheduleOutcome, ScheduleError>> =
    async {
        let definition = definitionFor jobId registration DateTime.UtcNow

        try
            match! store.Save definition with
            | Error error -> return Error(ScheduleError.StorageFailure(JobStoreError.describe error))
            | Ok() ->
                do! announce definition
                return Ok(Scheduled jobId)
        with ex ->
            return Error(ScheduleError.StorageFailure ex.Message)
    }

/// Does a trigger fire on its own? A job carrying one stands, running
/// occurrence after occurrence, until it is cancelled; a `Manual` job runs
/// only when asked.
let private recurring (trigger: Trigger) : bool =
    match trigger with
    | Manual -> false
    | CronTrigger _
    | ZonedCronTrigger _
    | OnEvent _ -> true

/// The job already holding `key` in the registration's scope: one the store
/// finds within the key's TTL, or, when the registration recurs, a recurring
/// job carrying the key that is not `Cancelled`, however long ago it was
/// created. A recurring job's key outlives its TTL while the job is live, so
/// a restart a year on recovers the job instead of minting a second one that
/// runs every occurrence again.
let private holderOf (store: IJobStore) (registration: JobRegistration) (key: IdempotencyKey) : Async<JobId option> = async {
    let now = DateTime.UtcNow

    match! store.FindByIdempotencyKey(registration.ScopeId, key.Key, key.TtlSeconds, now) with
    | Some existing -> return Some existing
    | None when not (recurring registration.Trigger) -> return None
    | None ->
        // Only a key the store has indexed at all can have a holder past its
        // TTL, so a key seen for the first time costs no listing.
        match! store.FindByIdempotencyKey(registration.ScopeId, key.Key, Int32.MaxValue, now) with
        | None -> return None
        | Some _ ->
            let! jobs = store.ListJobs registration.ScopeId

            return
                jobs
                |> List.tryFind (fun job ->
                    job.Status <> Cancelled
                    && recurring job.Trigger
                    && job.Idempotency |> Option.exists (fun held -> held.Key = key.Key))
                |> Option.map _.JobId
}

/// The lease a key's claim is taken for. The claim spans one lookup and one
/// save, never a run; a holder that dies mid-claim frees the key when it lapses.
let private claimLease = TimeSpan.FromSeconds 30.0

/// The lock id an idempotency key is claimed under: one per scope and key,
/// namespaced so it cannot collide with another subsystem's ids in a shared
/// store.
let private claimLockId (scopeId: string) (key: string) =
    $"toolup:job-schedule:%s{scopeId}:%s{JobStore.hashKey key}"

/// Both `Schedule` overloads, once each has settled the registration's scope:
/// validate, honour idempotency, persist. An idempotency key is CLAIMED on
/// `claim` across the lookup and the save, so two callers presenting one key
/// at once (two instances booting together, when `claim` is shared between
/// them) leave one job. A live job recovered by its key is `Coalesced` and
/// keeps the token it was issued; otherwise a fresh id is minted and `tagsFor`
/// settles the persisted tags for it (the typed overload seals its scope token
/// for that id).
let scheduleClaimed
    (claim: IDistributedLock)
    (store: IJobStore)
    (isRegistered: string -> bool)
    (announce: JobDefinition -> Async<unit>)
    (tagsFor: JobId -> Result<Map<string, string>, string>)
    (registration: JobRegistration)
    : Async<Result<ScheduleOutcome, ScheduleError>> =
    async {
        match validate isRegistered registration with
        | Error e -> return Error e
        | Ok() ->
            let createNew () = async {
                let jobId = Guid.NewGuid()

                match tagsFor jobId with
                | Error reason -> return Error(ScheduleError.StorageFailure reason)
                | Ok tags -> return! persistNew store announce jobId { registration with Tags = tags }
            }

            match registration.Idempotency with
            | Some key ->
                let! lease = DistributedLock.acquireBlocking claim (claimLockId registration.ScopeId key.Key) claimLease

                try
                    match! holderOf store registration key with
                    | Some existing -> return Ok(Coalesced existing)
                    | None -> return! createNew ()
                finally
                    // A release that fails costs only the lease's remaining TTL.
                    DistributedLock.releaseDetached ignore claim lease
            | None -> return! createNew ()
    }

/// `scheduleClaimed` on the process-wide in-process lock, which excludes
/// concurrent callers within this process and nothing across replicas.
let scheduleValidated
    (store: IJobStore)
    (isRegistered: string -> bool)
    (announce: JobDefinition -> Async<unit>)
    (tagsFor: JobId -> Result<Map<string, string>, string>)
    (registration: JobRegistration)
    : Async<Result<ScheduleOutcome, ScheduleError>> =
    scheduleClaimed InProcessDistributedLock.shared store isRegistered announce tagsFor registration

/// A status transition's read-decide-write: nothing for an unknown job or one
/// already in `status`; otherwise the job in `status`, with `NextRunAt`
/// re-armed from its trigger on `Active` and cleared on anything else.
/// Unguarded: an implementation that must exclude a concurrent dispatch holds
/// its own lock around it. A write the store did not persist is its `Error`.
let setStatus
    (store: IJobStore)
    (scopeId: string)
    (jobId: JobId)
    (status: JobStatus)
    : Async<Result<unit, JobStoreError>> =
    async {
        match! store.Get(scopeId, jobId) with
        | None -> return Ok()
        | Some job when job.Status = status -> return Ok()
        | Some job ->
            return!
                store.Update {
                    job with
                        Status = status
                        NextRunAt =
                            match status with
                            | Active -> computeNextRunAt job.Trigger DateTime.UtcNow
                            | _ -> None
                }
    }

/// The job a manual `TriggerOnce` may dispatch, or why it may not: an unknown
/// job, a `Cancelled` one, and a `Disabled` one (`Disable` stops dispatch,
/// and a manual fire is a dispatch) are refused before anything is started.
let triggerable (store: IJobStore) (scopeId: string) (jobId: JobId) : Async<Result<JobDefinition, TriggerError>> = async {
    match! store.Get(scopeId, jobId) with
    | None -> return Error(TriggerError.JobNotFound(scopeId, jobId))
    | Some job when job.Status = Cancelled -> return Error TriggerError.JobCancelled
    | Some job when job.Status = Disabled -> return Error TriggerError.JobDisabled
    | Some job -> return Ok job
}

/// The jobs an event written in `scopeId` dispatches: every `Active` job whose
/// `OnEvent` trigger names `eventType`. The store answers from its index of
/// on-event jobs; the rule is held here too, so a store that answers more
/// than it was asked never dispatches a job the event does not trigger.
let eventTriggered (store: IJobStore) (scopeId: string) (eventType: string) : Async<JobDefinition list> = async {
    let! jobs = store.EventTriggeredJobs(scopeId, eventType)

    return
        jobs
        |> List.filter (fun job ->
            job.Status = Active
            && match job.Trigger with
               | OnEvent declared -> declared = eventType
               | _ -> false)
}