// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

namespace ToolUp.Platform

open System

// ─── Background job substrate ────────────────────────────────────────
//
// Shared-layer types for the SDK's background-job substrate. Lives in
// the Fable-compatible `Shared/` layer so admin-UI client code can
// render the same `JobDefinition` / `JobRun` shapes the server
// persists, and so module authors can describe job schedules from any
// project that depends on `ToolUp.Platform`.
//
// **Design constraint — the portability contract is non-negotiable.**
// Every type below was shaped against the six rules so a future
// distributed companion (Akka.NET, Microsoft Orleans, Hangfire, cloud-
// managed) can implement the contract without retrofitting:
//
//   1. Identity by value. `JobId` is a `Guid`, never an `IActorRef` /
//      `IGrainReference`. Cancellation, status lookup, introspection
//      all happen by `JobId`.
//   2. Async at every boundary. (Enforced on `IJobScheduler` /
//      `IJobStore` / `IJobHandler` — see those files.)
//   3. Retry / supervision as data. `RetryPolicy` is a record carrying
//      `MaxAttempts` / backoff / dead-letter destination — no
//      callbacks, no supervision strategy types.
//   4. Stateless handlers between invocations. `JobContext` carries
//      everything a handler needs (`AccessContext`, attempt, payload,
//      trigger metadata) so the handler can run on any node and
//      survive Orleans grain deactivation / Akka.Persistence restart.
//   5. No cross-shard ordering promises. `JobDefinition.ShardKey`
//      enables affinity routing in distributed implementations;
//      ordering guarantees are limited to within a single key.
//   6. Precision declared at the lower bound. `Precision` is part of
//      `JobDefinition`; implementations that cannot honour the
//      requested granularity must reject at registration time, not
//      silently at execution.

/// Stable job identifier, value-typed (portability rule 1). Generated
/// by the scheduler at registration time and returned to the caller
/// for future cancellation / status lookups.
type JobId = Guid

/// Scheduling-granularity contract (portability rule 6).
/// Implementations that cannot honour the requested precision MUST
/// reject the `JobDefinition` at registration time rather than
/// silently delaying dispatch — `Orleans Reminders`, for instance, can
/// promise minute-level only and would reject a `Second` job at
/// `Schedule`.
type JobPrecision =
    /// Sub-minute granularity. The in-process default polls once per
    /// minute, so it does NOT support `Second` precision today (it
    /// rejects at registration via `IJobScheduler.Schedule`). Future
    /// distributed companions or a sub-minute hosted-service variant
    /// can opt in.
    | Second
    /// Minute granularity. The in-process default supports this.
    /// Distributed companions (Orleans Reminders, Hangfire's per-
    /// minute scheduler) support this.
    | Minute

/// Idempotency token. When a `JobDefinition` carries `Some` and the
/// store already holds an unfinished or recently-completed job whose
/// `Key` matches and whose creation timestamp is within `TtlSeconds`
/// of `now`, `Schedule` returns the existing `JobId` and does NOT
/// register a new job. This makes safe to re-issue the same scheduling
/// call after a transient failure without producing duplicate work.
///
/// Portability rule 1 / 4: matching is by value (`Key` string,
/// `TtlSeconds` int) so a distributed implementation can compute the
/// same lookup without sharing a process-local hash.
type IdempotencyKey = { Key: string; TtlSeconds: int }

/// Trigger discriminator. `CronTrigger` carries a 5-field cron string
/// (`Minute Hour DayOfMonth Month DayOfWeek`) read in UTC;
/// `ZonedCronTrigger` carries one read in an IANA time zone; `OnEvent`
/// fires when any `IEventStore` write matches the named `EventType`;
/// `Manual` jobs only run when `IJobScheduler.TriggerOnce` is called
/// explicitly.
///
/// Cron-triggered jobs carry their string verbatim — the scheduler
/// validates it, and the zone, at registration and rejects with
/// `ScheduleError.InvalidCron` rather than failing silently at the
/// next tick. Build a cron trigger with `Trigger.cron`, which gives a
/// job naming no zone exactly the `CronTrigger` it always had.
type Trigger =
    /// Standard 5-field cron expression. Supported syntax: `*` (any),
    /// integer values, comma lists (`1,5,9`), ranges (`9-17`),
    /// stepped ranges (`0-30/10`), step values (`*/5`), and month
    /// / weekday names (`JAN`, `MON-FRI`) in the Month and
    /// DayOfWeek fields. Validation is at
    /// `Schedule` time — invalid expressions are rejected, never
    /// silently deferred.
    | CronTrigger of expression: string
    /// Fires whenever a `ModuleEvent` with this `EventType` is
    /// written to `IEventStore` in the same scope. The handler
    /// receives the originating event's `Id` in `JobContext.TriggerSource`.
    | OnEvent of eventType: string
    /// Never fires automatically. The job sits in the store until
    /// an admin or another module calls `IJobScheduler.TriggerOnce`
    /// to dispatch it.
    | Manual
    /// A 5-field cron expression, in the grammar `CronTrigger` takes,
    /// read on the wall clock of the IANA time zone `timeZone` (for
    /// example `Europe/London`), so `0 7 * * *` fires at 07:00 local
    /// time on both sides of a daylight-saving change. Each local
    /// occurrence fires once: the local times a clock change skips fire
    /// once, at the instant the change ends, and a local time that
    /// occurs twice fires at its first occurrence. A zone the host does
    /// not know as an IANA zone is refused at `Schedule`.
    | ZonedCronTrigger of expression: string * timeZone: string

/// Readings and construction of a `Trigger`.
[<RequireQualifiedAccess>]
module Trigger =

    /// The cron trigger for `expression`, read in `timeZone` when one is
    /// named. No zone is the `CronTrigger` a job has always had, so a job
    /// naming none registers exactly as before.
    let cron (timeZone: string option) (expression: string) : Trigger =
        match timeZone with
        | None -> CronTrigger expression
        | Some zone -> ZonedCronTrigger(expression, zone)

    /// A cron trigger's expression and the zone it is read in (`None`
    /// for UTC); `None` for an event-driven or a manual trigger.
    let tryCron (trigger: Trigger) : (string * string option) option =
        match trigger with
        | CronTrigger expression -> Some(expression, None)
        | ZonedCronTrigger(expression, zone) -> Some(expression, Some zone)
        | OnEvent _
        | Manual -> None

/// Retry policy as data (portability rule 3). Distributed
/// implementations read these fields and map them onto their native
/// retry mechanism (Akka's `BackoffSupervisor`, Hangfire's
/// `AutomaticRetryAttribute`, Orleans' built-in retries) — no
/// `OnFailure` callback, no supervision strategy object that would
/// couple the contract to a specific runtime.
///
/// Backoff is exponential with `min(InitialBackoff * 2^(attempt-1), MaxBackoff)`.
/// `MaxAttempts` is inclusive — a value of 5 means up to 5 dispatches
/// before dead-lettering.
type JobRetryPolicy = {
    MaxAttempts: int
    InitialBackoff: TimeSpan
    MaxBackoff: TimeSpan
    /// Optional dead-letter destination — currently a free-form
    /// string identifying a downstream queue / topic / log target.
    /// `None` means "log + audit + notification only", which is the
    /// SDK default. Companions can interpret the string against
    /// their own conventions (e.g. an Akka companion routes to a
    /// dead-letter actor by name).
    DeadLetterDestination: string option
}

module JobRetryPolicy =
    /// SDK defaults: 3 attempts, 30s initial backoff, 30min cap, no
    /// dead-letter destination. Tuned for typical analytical jobs
    /// that fail because of transient resource pressure (DB lock,
    /// rate-limited upstream) and recover inside the half-hour
    /// window.
    let defaults: JobRetryPolicy = {
        MaxAttempts = 3
        InitialBackoff = TimeSpan.FromSeconds 30.0
        MaxBackoff = TimeSpan.FromMinutes 30.0
        DeadLetterDestination = None
    }

    /// Compute the delay before attempt `attempt` (1-indexed). Attempt
    /// 1 runs immediately — `delayFor 1` returns `TimeSpan.Zero`.
    /// Attempt 2 onwards uses exponential backoff capped at
    /// `MaxBackoff`. Mirrors `WebhookRetryPolicy.delayFor` so the two
    /// retry paths feel identical to operators.
    let delayFor (policy: JobRetryPolicy) (attempt: int) : TimeSpan =
        if attempt <= 1 then
            TimeSpan.Zero
        else
            let exponent = float (attempt - 1)
            let raw = policy.InitialBackoff.TotalMilliseconds * (2.0 ** exponent)
            let capped = min raw policy.MaxBackoff.TotalMilliseconds
            TimeSpan.FromMilliseconds capped

/// Lifecycle status of a single execution attempt. `JobRun.Status`
/// is one of these on each row in the run history.
type JobRunStatus =
    /// Queued but not yet picked up by a worker. Used by the in-
    /// process scheduler between detect-due and dispatch.
    | Pending
    /// Currently executing. A handler that takes longer than
    /// `RetryPolicy.MaxBackoff` before completing remains in this
    /// state until it returns.
    | Running
    /// Handler returned `JobResult.Success`. Terminal.
    | Succeeded
    /// Handler returned `JobResult.TransientFailure` or threw, AND retries
    /// remain. Triggers another dispatch after backoff.
    | Failed
    /// Handler exhausted `RetryPolicy.MaxAttempts` consecutive
    /// failures. Terminal — emits a `JobDeadLettered` audit event
    /// and a `SystemMessage` notification at `Warning` severity.
    | DeadLettered

    // ─── External hand-off states ────────────────────
    //
    // **New cases are APPENDED, deliberately.** `JobRunStatus` is a
    // persisted DU (`JobRun.Status`, `JobDefinition.LastRunStatus`)
    // written through `FableConverters`. Inserting a case mid-union
    // shifts every later case's `Tag`, so a representation that keys
    // on tag ordinal rather than case name would silently re-read
    // every historical `Failed` row as `DeadLettered`. Appending is
    // correct under BOTH representations, which is the only property
    // worth having here (GP 11).

    /// The handler returned `JobResult.HandedOff` and the
    /// work is now running on an external compute backend. **Not
    /// terminal, and not occupying a scheduler execution slot**: the
    /// dispatch lease was released the moment the handler returned, so
    /// this run costs nothing while it waits. The scheduler's
    /// reconciliation pass polls the persisted
    /// `JobRun.ExternalHandle` on each tick and drives the run to a
    /// terminal state (`Succeeded` / `Failed` / `DeadLettered` /
    /// `Cancelled`).
    | AwaitingExternal

    /// Terminal cancellation of an externally-run attempt:
    /// the backend reported `ExternalOutcome.Cancelled` (an operator
    /// action, a pre-emption, a backend-side timeout). Distinct from
    /// `DeadLettered` because a cancellation is not a failure — it
    /// emits no dead-letter notification and does NOT bump
    /// `ConsecutiveFailures`.
    ///
    /// **Named `ExternallyCancelled`, not `Cancelled`, on purpose.**
    /// `JobStatus.Cancelled` already exists in this namespace and is
    /// declared *after* this union, so a bare `Cancelled` here would be
    /// shadowed at every unqualified call site — silently binding the
    /// job-definition status where an attempt status was meant. The
    /// name also carries the distinction that matters: `JobStatus`
    /// cancels the *definition*, this cancels one *attempt*.
    | ExternallyCancelled

/// Top-level job state. `Active` is the steady state; `Disabled`
/// stops dispatch without deleting (admin can re-enable);
/// `Cancelled` is a terminal "do not run" marker that the cleanup
/// task can prune later.
type JobStatus =
    | Active
    | Disabled
    | Cancelled

/// Persisted job definition. Owns the schedule (`Trigger`),
/// dispatch policy (`RetryPolicy`, `Idempotency`), and current
/// runtime state (`NextRunAt`, `LastRunStatus`, `ConsecutiveFailures`).
///
/// One blob per job under `_platform/jobs/{scopeId}/{jobId}.json`,
/// matching the `_platform/audit/`, `_platform/events/`,
/// `_platform/webhooks/` precedents. All mutation goes through
/// `IJobStore.Update`; the scheduler itself never mutates the in-
/// memory record outside the store boundary.
type JobDefinition = {
    JobId: JobId
    ScopeId: string
    /// Logical handler name registered with the scheduler at compose
    /// time (`IJobScheduler.RegisterHandler`). The scheduler looks
    /// the implementation up by name on every dispatch — handlers
    /// live in DI / module registration, not in the persisted record.
    Handler: string
    /// Pre-serialised payload string. Modules serialise to JSON
    /// before scheduling and re-deserialise inside their handler
    /// — keeps the store free of `obj`-typed columns and makes the
    /// payload Fable-compatible. The SDK ships no `obj`-blob path.
    Payload: string
    Trigger: Trigger
    Idempotency: IdempotencyKey option
    RetryPolicy: JobRetryPolicy
    /// Affinity hint for distributed implementations (portability
    /// rule 5). The in-process default ignores it; an Akka cluster-
    /// sharded scheduler routes jobs with the same `ShardKey` to
    /// the same node so they execute serially. Ordering guarantees
    /// are limited to within a single key.
    ShardKey: string option
    Precision: JobPrecision
    Status: JobStatus
    CreatedAt: DateTime
    /// `userId` of the principal that called `Schedule`. Audit and
    /// admin-UI display only — at execution time the handler runs
    /// with a system-synthesised `AccessContext` for the job's
    /// scope, not with this user's permissions (required for
    /// cron-driven jobs that run when no user is online).
    CreatedBy: string
    /// Computed from `Trigger`. `Some t` (UTC) for a cron trigger,
    /// `None` for `OnEvent` / `Manual` (event-driven and manual
    /// jobs have no schedulable advance time).
    NextRunAt: DateTime option
    LastRunAt: DateTime option
    LastRunStatus: JobRunStatus option
    LastRunError: string option
    /// Bumped on every `DeadLettered` outcome; reset to `0` on
    /// `Succeeded`. `IJobScheduler` honours this for auto-disable
    /// the same way `WebhookDispatcher` does for subscriptions
    /// (`DisableAfterConsecutiveFailures` is a planned follow-up,
    /// not in the first cut).
    ConsecutiveFailures: int
    /// Free-form metadata the scheduler ignores; admin UIs and
    /// downstream telemetry can read it. E.g. `["origin", "module-X"]`,
    /// `["replay-of", "<old jobId>"]`.
    Tags: Map<string, string>
    /// The warning the last run ended with, when it ended `Succeeded` with
    /// one (`JobResult.SuccessWithWarning`); `None` after every other
    /// ending, a plain success included, which clears it. The jobs view
    /// shows it beside the status.
    ///
    /// **Additive-field back-compat (GP 11).** A definition written before
    /// the field existed carries no `LastRunWarning` property; the converter
    /// reads the absent reference-typed field as `null`, which is `None`.
    LastRunWarning: string option
}

/// Per-attempt run history row. One per dispatch attempt — a job that
/// succeeds on the first try produces one `JobRun`, a job that
/// dead-letters after 3 attempts produces 3 (Pending → Running →
/// Failed, then a 4th `DeadLettered`).
///
/// Persisted alongside the definition under
/// `_platform/jobs/{scopeId}/{jobId}/runs/{runId}.json`.
type JobRun = {
    RunId: Guid
    JobId: JobId
    ScopeId: string
    Attempt: int
    StartedAt: DateTime
    CompletedAt: DateTime option
    Status: JobRunStatus
    Error: string option
    DurationMs: int64 option
    /// The external-compute handle this attempt handed off
    /// to, `Some` only while `Status = AwaitingExternal` and on the
    /// terminal row that reconciliation wrote for it. `None` for every
    /// ordinary in-process attempt.
    ///
    /// **The handle is persisted here, and that is the whole point of
    /// the field.** Restart durability is not a nice-to-have for this
    /// state: the run is waiting on work that outlives the process, so
    /// a handle held only in memory would strand the external job on
    /// the first deploy — the scheduler would have no way to ask the
    /// backend what became of it, and no way to complete or fail the
    /// run. Reconciliation reads exactly this field.
    ///
    /// **Additive-field back-compat (GP 11).** A `JobRun` blob written
    /// before external hand-off carries no `ExternalHandle` property at all.
    /// F# `None` is represented as `null`, and the converter yields
    /// `null` for an absent reference-typed field, so a legacy row
    /// deserialises to `None` — the correct value, not a broken one.
    /// That coincidence is load-bearing enough to be pinned by a test
    /// rather than trusted (`FableConverters` has bitten this estate
    /// both ways: a missing list field arrives as `null` where `[]` was
    /// assumed, and `Fable.SimpleJson` throws outright on the client).
    ExternalHandle: ExternalHandle option
    /// The warning a `Succeeded` attempt ended with
    /// (`JobResult.SuccessWithWarning`): the job did its work, and something
    /// in it an operator should see. `None` on every other attempt; a row
    /// written before the field existed reads as `None` (GP 11, as above).
    Warning: string option
}

/// What caused this run. The handler reads this to distinguish a
/// scheduled dispatch from an event-driven dispatch from an explicit
/// admin trigger. Carries enough context for an event-driven job
/// to retrieve the originating event from `IEventStore`.
type TriggerSource =
    /// Cron tick fired this run.
    | ScheduledByCron
    /// `OnEvent` matched this run. Handler can read the originating
    /// event by id from `IEventStore`.
    | ScheduledByEvent of eventType: string * eventId: Guid
    /// `IJobScheduler.TriggerOnce` was called.
    | ScheduledManually of byUserId: UserId

/// Job execution context — passed to every `IJobHandler.Execute` call
/// (portability rule 4: stateless handlers receive all state via this
/// record). The scheduler synthesises a fresh `JobContext` on every
/// dispatch attempt; handlers never observe in-memory state from
/// previous attempts.
type JobContext = {
    JobId: JobId
    ScopeId: string
    /// The scope the job runs under as a `ResolvedScope` —
    /// the typed form of `ScopeId`, for handlers that read or write a
    /// store through its resolver-minted overloads.
    ///
    /// A job scheduled through `IJobScheduler.Schedule(scope, …)` with a
    /// scope the platform's resolution minted runs under THAT scope: the
    /// scheduler persists a token the platform's carrier issued for the job
    /// and the platform re-mints it here on every dispatch. A job scheduled through the string
    /// `Schedule(registration)` — or by a scheduler that cannot re-mint —
    /// runs under `ResolvedScope.anonymous`, never a widening. `ScopeId`
    /// is unchanged either way, so a handler that reads only the string
    /// sees no difference (GP 11).
    Scope: ResolvedScope
    /// System-synthesised access context for the job's scope. Carries
    /// the team / individual scope but NOT the scheduling user's
    /// permissions — cron jobs run when no user is online, so a
    /// permission-bound `AccessContext` would leak the original
    /// caller's authority. Handlers requiring a specific user
    /// principal must capture it in `Payload` and re-resolve.
    AccessContext: AccessContext
    Attempt: int
    Trigger: Trigger
    TriggerSource: TriggerSource
    /// When the scheduler decided this run was due. Used for SLA
    /// telemetry — `RunningAt - ScheduledAt = queue latency`.
    ScheduledAt: DateTime
    /// When `Execute` was called. Set by the scheduler immediately
    /// before invoking the handler.
    RunningAt: DateTime
    /// The job's persisted payload. Handlers deserialise from this
    /// string into their own DTO shape. Empty string is permitted
    /// for parameter-less jobs.
    Payload: string
    /// Optional dead-letter destination from `RetryPolicy`. Handlers
    /// can route to it directly when they choose to mark a run as
    /// permanently failed (e.g., a malformed payload they know cannot
    /// recover) by returning `JobResult.PermanentFailure`.
    DeadLetterDestination: string option
}

/// Handler outcome. `Success` finalises the run as `Succeeded` and
/// resets `ConsecutiveFailures`. `TransientFailure` triggers retry
/// per `RetryPolicy`. `PermanentFailure` skips remaining retries and
/// goes straight to `DeadLettered` — reserve for shapes the handler
/// knows can never succeed (malformed payload, missing prerequisite).
///
/// `HandedOff` is the fourth outcome: "I did not do the
/// work, I arranged for it to be done elsewhere, here is the receipt."
type JobResult =
    | Success
    | TransientFailure of error: string
    | PermanentFailure of error: string

    /// The handler submitted the work to an external compute
    /// backend and is returning the `ExternalHandle` **instead of a
    /// result**. The attempt is neither a success nor a failure yet: the
    /// scheduler records the run as `AwaitingExternal`, persists the
    /// handle, releases the dispatch lease, and reconciles the handle to
    /// a terminal outcome on later ticks.
    ///
    /// This is the case that makes the hand-off *non-blocking*. Without
    /// it a handler wanting external compute had to `Submit` and then
    /// poll in its own body, holding a dispatch lease for the entire
    /// remote duration — hours, for a training run — and losing the
    /// whole submission to a restart because nothing durable recorded
    /// that the remote work existed.
    ///
    /// **Additive (GP 11).** A handler that never returns this case is
    /// byte-unaffected: it is a new case at the END of the union (see
    /// `JobRunStatus` for why the position matters), and every existing
    /// `Success` / `TransientFailure` / `PermanentFailure` path in the
    /// scheduler is untouched.
    | HandedOff of handle: ExternalHandle

    /// The handler did its work and the run SUCCEEDED, with a warning an
    /// operator should see: the run row is `Succeeded` and carries
    /// `JobRun.Warning`, the definition's `LastRunWarning` is set, and
    /// `ConsecutiveFailures` resets exactly as on `Success`. A grounded
    /// narrative that published with claims withheld returns this.
    ///
    /// **A result case, not a `JobRunStatus` case.** The job did succeed, so
    /// the status it records is `Succeeded`; a new status would break every
    /// exhaustive match over a persisted union. Appended at the END of this
    /// union for the reason `HandedOff` is (GP 11).
    | SuccessWithWarning of warning: string

/// Caller-supplied scheduling request. Differs from `JobDefinition`
/// only in fields the scheduler computes itself — `JobId`,
/// `CreatedAt`, `NextRunAt`, `LastRunAt`, `LastRunStatus`,
/// `LastRunError`, `ConsecutiveFailures`, `Status`. Callers fill in
/// the registration-time intent; the scheduler stamps the rest.
///
/// Lives in the shared layer so the Fable admin UI and module client
/// code can construct registrations and submit them through the
/// `JobApi` ToolUp.Remoting surface.
type JobRegistration = {
    /// Logical scope to register the job under. The scheduler stamps
    /// this verbatim into `JobDefinition.ScopeId`. The handler-side
    /// `JobApi` validates that this matches the caller's resolved
    /// scope before forwarding to `IJobScheduler`. Ignored by the typed
    /// `IJobScheduler.Schedule(scope, registration)` overload,
    /// which registers the job under `scope.ScopeId`.
    ScopeId: string
    Handler: string
    Payload: string
    Trigger: Trigger
    Idempotency: IdempotencyKey option
    RetryPolicy: JobRetryPolicy
    ShardKey: string option
    Precision: JobPrecision
    /// User id of the principal that scheduled the job. Stamped into
    /// `JobDefinition.CreatedBy` for audit. The handler overwrites
    /// any caller-supplied value with the resolved
    /// `AccessContext.UserId` so the wire field is informational
    /// only — callers can still read it through the admin UI.
    CreatedBy: string
    Tags: Map<string, string>
}

/// Why a `Schedule` call failed. Distinguishes user errors (invalid
/// cron, unknown handler, unsupported precision) from infrastructure
/// errors (storage unreachable). Admin UIs render the cases
/// differently — invalid cron is recoverable client-side, storage
/// failure needs operator escalation.
type ScheduleError =
    /// A cron trigger carried an expression that did not parse
    /// against the supported subset (`*`, integers, commas, `*/N`), or
    /// named a time zone this host does not know as an IANA zone; the
    /// reason says which. The string is round-tripped so the admin UI
    /// can highlight the offending part.
    | InvalidCron of expression: string * reason: string
    /// `JobDefinition.Handler` is not registered with this scheduler.
    /// The scheduler maintains the registered-handler set at
    /// `RegisterHandler` time so this is a registration miss, not
    /// a transient lookup failure.
    | HandlerNotRegistered of name: string
    /// Implementation cannot honour the requested precision
    /// (portability rule 6). The in-process default rejects `Second`;
    /// future minute-only distributed companions reject `Second`
    /// similarly.
    | PrecisionUnsupported of supplied: JobPrecision * supported: JobPrecision list
    /// Persistence layer threw or returned an unexpected error.
    /// Wraps the inner message verbatim for diagnostics.
    | StorageFailure of string

// ─── Long-running job progress checkpoints ───────────────
//
// The scheduler surfaces terminal outcomes and nothing between them, so a
// multi-hour run is an opaque `Running` until it finishes and an operator
// cannot tell a healthy job from a hung one. A `ProgressCheckpoint` is the
// unit that closes that gap: "37%", "epoch 4/10", "materialising
// embeddings".
//
// **Two consumers, two durability postures, one type.** Every checkpoint
// fans out to `INotificationChannel` for the live progress bar — transient,
// best-effort, coalesced under load. A `Durable = true` checkpoint ALSO
// persists to `IEventStore`, which is the audit timeline that answers "how
// long did epoch 4 take" after the fact. The flag is the caller's
// declaration of which it wants; nothing infers it.
//
// **Fable-safe by construction.** BCL primitives + F# records only, so the
// type ships in the Fable-packed source and the admin UI renders the same
// shape the server publishes (GP 10). No `AsyncLocal`, no server tier, no
// notification/event-store type is named here — the sink that consumes
// these lives in `ToolUp.Platform.Server` and the reporter seam below is
// the only thing a handler touches.

/// A single progress observation from a long-running job.
///
/// `Fraction` is `float option` in `[0, 1]` and the `option` is
/// load-bearing: a stage that genuinely cannot estimate completion says
/// `None` rather than inventing a number, exactly as
/// `ExternalOutcome.Running` does. Values outside the range are clamped by
/// `ProgressCheckpoint.create` rather than rejected — a progress report is
/// never worth failing a job over.
type ProgressCheckpoint = {
    /// Completion in `[0, 1]`, or `None` when the stage cannot estimate.
    /// `Some 1.0` marks the run's terminal checkpoint — see
    /// `ProgressCheckpoint.isTerminal`, which the coalescer consults
    /// before any shedding decision.
    Fraction: float option
    /// Operator-facing description of what is happening now
    /// ("materialising embeddings"). Never a credential, and never a
    /// payload dump — this string reaches an end user's progress bar.
    Message: string
    /// Optional coarse phase label ("epoch 4/10", "extract", "score").
    /// Distinct from `Message` so a UI can group checkpoints by stage
    /// without parsing prose.
    Stage: string option
    /// When the reporting side observed this progress — NOT when the sink
    /// received it. The coalescer measures its rate-limit window against
    /// this field, so a caller replaying buffered checkpoints gets
    /// truthful shedding rather than a burst that all looks simultaneous.
    At: DateTime
    /// `true` ⇒ also persist to `IEventStore` for the durable timeline,
    /// and never shed under rate limiting. Reserve it for checkpoints
    /// worth keeping after the run ends (stage boundaries), not for every
    /// tick of a progress bar — a durable checkpoint is a blob write.
    Durable: bool
}

module ProgressCheckpoint =
    /// Clamp a caller-supplied fraction into `[0, 1]`, mapping `NaN` to
    /// `None`. A malformed progress number is never a reason to fail the
    /// work that reported it.
    let clampFraction (fraction: float option) : float option =
        match fraction with
        | None -> None
        | Some f when Double.IsNaN f -> None
        | Some f -> Some(max 0.0 (min 1.0 f))

    /// Build a transient checkpoint (`Durable = false`) stamped `At =
    /// DateTime.UtcNow`, with the fraction clamped.
    let create (fraction: float option) (message: string) : ProgressCheckpoint = {
        Fraction = clampFraction fraction
        Message = message
        Stage = None
        At = DateTime.UtcNow
        Durable = false
    }

    /// `create` plus a stage label.
    let createAt (fraction: float option) (message: string) (stage: string option) (at: DateTime) : ProgressCheckpoint = {
        Fraction = clampFraction fraction
        Message = message
        Stage = stage
        At = at
        Durable = false
    }

    /// Mark a checkpoint durable — it persists to `IEventStore` and is
    /// never shed by the coalescer.
    let durable (checkpoint: ProgressCheckpoint) : ProgressCheckpoint = { checkpoint with Durable = true }

    /// Attach a stage label.
    let withStage (stage: string) (checkpoint: ProgressCheckpoint) : ProgressCheckpoint = {
        checkpoint with
            Stage = Some stage
    }

    /// `true` when this checkpoint reports completion (`Fraction >= 1.0`).
    ///
    /// **This predicate is why coalescing is safe.** The rate limiter
    /// consults it BEFORE the interval window, so the checkpoint that says
    /// "done" cannot be the one dropped as too-frequent — which is the
    /// single failure a progress bar cannot recover from (it would sit at
    /// 94% forever on a job that succeeded).
    let isTerminal (checkpoint: ProgressCheckpoint) : bool =
        match checkpoint.Fraction with
        | Some f -> f >= 1.0
        | None -> false

/// Rate-limit policy for the transient (notification) leg of progress
/// fan-out. Retry/shedding behaviour as data, not as a callback
/// (GP 12 rule 3).
type ProgressCoalescePolicy = {
    /// Minimum spacing between two published transient checkpoints for one
    /// job. A checkpoint arriving inside the window is superseded by the
    /// next one that clears it — coalesced to the latest value, not
    /// buffered and replayed. `TimeSpan.Zero` publishes everything.
    MinInterval: TimeSpan
}

module ProgressCoalescePolicy =
    /// One transient publish per second per job. Chosen against the
    /// consumer, not the producer: a progress bar redrawing faster than
    /// this is imperceptible, while a tight handler loop can emit
    /// thousands of checkpoints a second and flood every SSE connection in
    /// the scope.
    let defaults = {
        MinInterval = TimeSpan.FromSeconds 1.0
    }

    /// Publish every checkpoint — no shedding. For tests and for
    /// deployments whose handlers self-throttle.
    let unlimited = { MinInterval = TimeSpan.Zero }

module ProgressCoalescer =
    /// Should this checkpoint be published on the transient leg?
    ///
    /// Pure and total, so the shedding rule is unit-testable without a
    /// sink, a channel, or a clock. **The three never-shed arms are
    /// evaluated before the interval check, and that order is the
    /// contract** — reversing it would let a burst of intermediate
    /// checkpoints swallow the terminal one.
    ///
    /// - a terminal checkpoint (`Fraction >= 1.0`) always publishes;
    /// - a `Durable = true` checkpoint always publishes (it is already
    ///   paying for a blob write; suppressing its live twin would make the
    ///   audit timeline and the progress bar disagree);
    /// - the first checkpoint for a job always publishes, so a UI gets an
    ///   immediate frame instead of waiting out one window;
    /// - otherwise publish only once `MinInterval` has elapsed since the
    ///   last published checkpoint.
    let shouldPublish
        (policy: ProgressCoalescePolicy)
        (lastPublishedAt: DateTime option)
        (checkpoint: ProgressCheckpoint)
        : bool =
        if ProgressCheckpoint.isTerminal checkpoint then
            true
        elif checkpoint.Durable then
            true
        else
            match lastPublishedAt with
            | None -> true
            | Some last -> checkpoint.At - last >= policy.MinInterval

/// The handler-facing progress seam. A handler reports through this and
/// never resolves a sink from DI — `ctx.Progress` (the `JobContext`
/// extension in `ToolUp.Platform.Server`) hands one over already bound to
/// the running job's id and scope, so a handler cannot report progress
/// against someone else's job (GP 4).
///
/// An interface rather than a function record so the no-op is a shared
/// singleton and an implementation can hold coalescing state without it
/// leaking onto the seam.
type IJobProgressReporter =
    /// Report one checkpoint. Best-effort by contract: implementations
    /// swallow and log their own transport failures, so a handler never
    /// needs to guard a progress call and progress reporting can never be
    /// the reason a job fails.
    abstract Report: checkpoint: ProgressCheckpoint -> Async<unit>

module JobProgressReporter =
    /// The reporter a handler gets when the deployment composed no
    /// progress sink (GP 13). Allocation-free per call and returns an
    /// already-completed async — `ctx.Progress.Report` in an unconfigured
    /// deployment costs one interface dispatch and no I/O.
    let noOp =
        { new IJobProgressReporter with
            member _.Report(_checkpoint: ProgressCheckpoint) = async.Return()
        }

/// Wire payload for a progress checkpoint published on
/// `INotificationChannel`. Flat and Fable-safe: the client deserialises
/// this record from the `CustomNotification` payload and drives a progress
/// bar from it, so it carries the ids needed to route without a second
/// lookup.
type JobProgressPayload = {
    JobId: JobId
    ScopeId: string
    /// Registered handler name, when the publisher knows it (the scheduler
    /// does; a handler reporting through `ctx.Progress` does not, and gets
    /// `None` rather than a fabricated label).
    Handler: string option
    Fraction: float option
    Message: string
    Stage: string option
    At: DateTime
    Durable: bool
}

module JobProgress =
    /// Reserved `CustomNotification` key for progress checkpoints.
    ///
    /// **A reserved key rather than a new `Notification` DU case, and that
    /// is deliberate.** A new case would force every `match` over
    /// `Notification` in every consumer to grow an arm — a source-breaking
    /// change for a purely additive feature (GP 11) — and would retype the
    /// DU in the public baseline. `CustomNotification` is the sanctioned
    /// extension point for exactly this, and the platform-reserved
    /// `_platform.*` prefix is what keeps the key from colliding with a
    /// module-owned one.
    ///
    /// The literal IS the wire contract: a client subscribing to progress
    /// matches this string. Payload shape is `JobProgressPayload`.
    [<Literal>]
    let NotificationKey = "_platform.jobs.progress"

    /// `IEventStore` event type for a durable checkpoint, written under
    /// `SourceModule = "_platform.jobs"` alongside the five
    /// lifecycle events. Payload shape is `JobProgressPayload`.
    [<Literal>]
    let EventType = "JobProgressCheckpoint"

    /// `IEventStore.SourceModule` durable checkpoints are written under —
    /// the same `_platform.jobs` the five lifecycle events use, so
    /// one `ReadBySource` returns a run's whole story in order.
    ///
    /// **Duplicated from `JobScheduler.JobsSourceModule` rather than
    /// referenced, deliberately.** The sink compiles before the scheduler
    /// (the scheduler depends on the seam, not the reverse), so the
    /// foundational tier cannot back-reference the literal. This is the
    /// same call the reserved-notification-kind convention makes: the wire
    /// value is the contract, not the F# constant. `JobProgressTests`
    /// asserts the two are equal, so a divergence fails a test rather than
    /// silently splitting the jobs event stream in two.
    [<Literal>]
    let SourceModule = "_platform.jobs"

    /// Lift a checkpoint into its wire payload for the given job.
    let toPayload (jobId: JobId) (scopeId: string) (handler: string option) (checkpoint: ProgressCheckpoint) = {
        JobId = jobId
        ScopeId = scopeId
        Handler = handler
        Fraction = checkpoint.Fraction
        Message = checkpoint.Message
        Stage = checkpoint.Stage
        At = checkpoint.At
        Durable = checkpoint.Durable
    }