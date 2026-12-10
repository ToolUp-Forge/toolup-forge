namespace ToolUp.Platform.Jobs

open ToolUp.Platform

open System

// ─── IJobScheduler ───────────────────────────────────────────────
//
// Top-level orchestrator for the background-job substrate.
// Combines the scheduling policy (when does a job run?) with the
// dispatch policy (which handler runs it?). Modules and admin UIs
// see this surface; `IJobStore` and `IJobHandler` are dependencies
// the scheduler resolves internally.
//
// **One scheduler per process.** The SDK ships an in-process default
// (`InProcessJobScheduler`) registered as a singleton. Distributed
// companions (Akka, Orleans, Hangfire) replace this singleton with
// their own implementation; the interface below is what they bind
// to. The in-process default ticks once per minute — `Second`
// precision is rejected at registration via
// `ScheduleError.PrecisionUnsupported`.
//
// **The portability rules** (all six honoured below):
//
//   1. Identity by value. Every method takes / returns `JobId` (Guid)
//      and `ScopeId` (string) — no live handles.
//   2. Async at every boundary. Every method returns `Async<_>`.
//   3. Retry / supervision as data. `RetryPolicy` is a record on the
//      `JobDefinition` the caller supplies; the scheduler reads it
//      on every retry decision. No `OnFailure` callbacks.
//   4. Stateless handlers between invocations. `IJobHandler.Execute`
//      receives state via `JobContext`.
//   5. No cross-shard ordering promises. `JobDefinition.ShardKey` is
//      an affinity hint; the in-process default ignores it (single
//      process — every job runs in the same scheduler).
//   6. Precision at the lower bound. `Schedule` rejects
//      `JobPrecision.Second` with
//      `PrecisionUnsupported(Second, [Minute])` when the
//      implementation is the in-process default.

// `JobRegistration` lives in the shared layer (`Shared/JobTypes.fs`)
// so the Fable admin UI and module client code can construct
// registrations and submit them through the `JobApi` ToolUp.Remoting
// surface.

/// What a `Schedule` call did with a registration that passed validation.
///
/// A registration carrying an `Idempotency` key whose live job already
/// exists in the scope is not registered again: the call answers
/// `Coalesced` with the existing job's id and creates nothing. Every other
/// accepted registration answers `Scheduled` with the id it was given. The
/// caller can therefore tell a job it created from one it did not, and a
/// caller that fires what it schedules fires only `Scheduled`, so a replayed
/// request runs its work once.
type ScheduleOutcome =
    /// A new job was persisted under this id.
    | Scheduled of JobId
    /// A live job with the registration's idempotency key already exists in
    /// the scope; nothing was created. This is that job's id.
    | Coalesced of JobId

module ScheduleOutcome =
    /// The job id the outcome names, whether it was created or recovered.
    let jobId (outcome: ScheduleOutcome) : JobId =
        match outcome with
        | Scheduled jobId
        | Coalesced jobId -> jobId

    /// `true` when the call created the job.
    let isScheduled (outcome: ScheduleOutcome) : bool =
        match outcome with
        | Scheduled _ -> true
        | Coalesced _ -> false

/// Why `TriggerOnce` dispatched nothing. Every case is a refusal taken before
/// a run row exists: no attempt was started and nothing was written.
[<RequireQualifiedAccess>]
type TriggerError =
    /// No job with this id exists in the scope.
    | JobNotFound of scopeId: string * jobId: JobId
    /// The job is `Cancelled`; it never runs again.
    | JobCancelled
    /// The job is `Disabled`. `Disable` stops dispatch, and a manual fire is
    /// a dispatch; `Enable` it first.
    | JobDisabled
    /// The scheduler is stopping and accepts no new dispatch.
    | SchedulerStopping
    /// A quota decorator refused the fire before it reached the scheduler.
    | QuotaExceeded of breach: ToolUp.Platform.Usage.QuotaBreached
    /// The scheduler's backend refused to start the dispatch (for example a
    /// Quartz `TriggerJob` that threw). Carries the backend's account of it.
    | DispatchRefused of reason: string

[<RequireQualifiedAccess>]
module TriggerError =
    /// The refusal as a sentence: the text `TriggerOnce` answered with when
    /// its error was a string, so a wire that still carries one (the job
    /// admin API) is unchanged.
    let message (error: TriggerError) : string =
        match error with
        | TriggerError.JobNotFound(scopeId, jobId) -> $"Job %A{jobId} not found in scope %s{scopeId}"
        | TriggerError.JobCancelled -> "Cannot trigger a cancelled job"
        | TriggerError.JobDisabled -> "Cannot trigger a disabled job; enable it first"
        | TriggerError.SchedulerStopping -> "Cannot trigger a job while the scheduler is stopping"
        | TriggerError.QuotaExceeded breach ->
            sprintf
                "Job concurrency quota exceeded: limit=%M requested=%M scope=%s"
                breach.Limit
                breach.Requested
                breach.ScopeId
        | TriggerError.DispatchRefused reason -> reason

/// Why a `Cancel` / `Disable` / `Enable` changed nothing. Every
/// case leaves the job exactly as it was, so every case is safe to retry.
[<RequireQualifiedAccess>]
type JobTransitionError =
    /// An in-flight dispatch holds the job's lease (typically asleep in its
    /// retry backoff) and did not release it within the scheduler's wait.
    | Busy of scopeId: string * jobId: JobId * waited: System.TimeSpan
    /// The job store did not persist the transition.
    | StoreFailed of JobStoreError

[<RequireQualifiedAccess>]
module JobTransitionError =
    /// The refusal as a sentence, for the job admin API and a log line.
    let message (error: JobTransitionError) : string =
        match error with
        | JobTransitionError.Busy(_, jobId, waited) ->
            $"Job %O{jobId} is busy: an in-flight dispatch holds its lease (waited %.0f{waited.TotalMilliseconds} ms). Nothing was changed; retry shortly."
        | JobTransitionError.StoreFailed error -> JobStoreError.describe error

/// Raised by `JobTransition.orRaise`.
exception JobTransitionFailed of JobTransitionError with
    override this.Message = JobTransitionError.message this.Data0

module JobTransition =
    /// Await a `Cancel` / `Disable` / `Enable` and raise `JobTransitionFailed`
    /// on `Error` — the adapter for a caller whose failure path is already an
    /// exception. A caller that can decide (retry a `Busy`, report a
    /// `StoreFailed`) matches the `Result` instead.
    let orRaise (transition: Async<Result<unit, JobTransitionError>>) : Async<unit> = async {
        match! transition with
        | Ok() -> ()
        | Error error -> return raise (JobTransitionFailed error)
    }

type IJobScheduler =
    /// Register a handler under `name`. Idempotent — re-registering
    /// the same name with a different implementation overwrites the
    /// previous binding. Modules typically call this once at compose
    /// time (`ServerModule.Server.fs`); the SDK does NOT call it per
    /// request.
    abstract RegisterHandler: name: string * handler: IJobHandler -> unit

    /// Async-boundary companion to `RegisterHandler` (portability rule
    /// 2). A distributed scheduler companion (Akka / Orleans / Hangfire)
    /// that registers handlers *over the network* — rather than purely
    /// at compose time in one process — needs an awaitable, fallible
    /// registration seam: a synchronous `RegisterHandler` would force it
    /// either to block (a rule-2 violation) or to break this interface
    /// later, and retrofitting rule 2 is destructive (see
    /// `docs/platform/portability-rules.md`). Adding the overload now,
    /// while the only implementation is in-process, keeps the seam
    /// available before the first distributed companion needs it.
    ///
    /// The in-process default implements this by performing the same
    /// registration as `RegisterHandler` and returning `Ok ()` —
    /// compose-time registration stays synchronous and free; nothing is
    /// forced through the async path that doesn't need it. `Error`
    /// carries an implementation-specific message (e.g. a cluster
    /// gossip / quorum timeout).
    abstract RegisterHandlerAsync: name: string * handler: IJobHandler -> Async<Result<unit, string>>

    /// Submit a new job. Answers `Scheduled jobId` when a definition was
    /// persisted.
    ///
    /// Validation chain (in order):
    ///   1. `Trigger.CronTrigger` parses against the supported cron
    ///      subset (`*`, integers, commas, `*/N`).
    ///   2. `Handler` is a registered name.
    ///   3. `Precision` is supported by this implementation.
    /// First failure short-circuits with the appropriate
    /// `ScheduleError` case.
    ///
    /// Idempotency: if `Idempotency` is `Some` and a live job with the same
    /// key exists in the same scope within the TTL, nothing is registered
    /// and the call answers `Coalesced` with the existing `JobId`. The caller
    /// can tell the two apart, and a caller that fires what it schedules
    /// fires only a `Scheduled` job, so submitting twice runs the work once.
    abstract Schedule: registration: JobRegistration -> Async<Result<ScheduleOutcome, ScheduleError>>

    /// Submit a new job under a scope the platform's scope resolution
    /// minted. The same validation chain and idempotency rule
    /// as the string overload; the job is registered under
    /// `scope.ScopeId`, and `registration.ScopeId` is ignored.
    ///
    /// What this overload adds is PROVENANCE: the scheduler records on the
    /// job definition that its scope was resolver-minted, and when the job
    /// runs it hands the same scope back on `JobContext.Scope`, so a
    /// handler can call a store's `ResolvedScope` members with the scope
    /// the scheduling request resolved to rather than a string it carried.
    /// A job scheduled through the string overload runs under the
    /// anonymous scope on that field — never a widening.
    ///
    /// Re-minting is the platform's act: the scope rides the
    /// definition as a token the platform's `ScopeCarrier` issued for this
    /// job, and a dispatch redeems it through the same carrier, so an
    /// implementation outside the platform's server tier re-mints exactly
    /// as the in-process default does (`CarriedJobScope`). Neither can
    /// promote a string: a token re-mints only the scope it was issued for,
    /// for the job it was issued for. Passing `ResolvedScope.anonymous` here
    /// registers an ordinary job under the anonymous scope.
    abstract Schedule:
        scope: ResolvedScope * registration: JobRegistration -> Async<Result<ScheduleOutcome, ScheduleError>>

    /// Cancel a job — sets `Status = Cancelled`. The scheduler skips
    /// it on subsequent ticks; no further runs are dispatched. Does
    /// not delete the record (history remains for audit).
    /// Answers `Ok` on success; idempotent — cancelling an already-
    /// cancelled or unknown job is a no-op `Ok`.
    ///
    /// The transition takes the job's lease, which an
    /// in-flight dispatch holds across its retry backoff. The in-process
    /// scheduler waits for it a bounded time (five seconds) and then
    /// REFUSES with `JobTransitionError.Busy`, which changes nothing and is
    /// safe to retry, rather than parking the caller behind the backoff
    /// sleep. A transition the job store did not persist is `StoreFailed`
    ///. `Disable` and `Enable` behave the same way.
    abstract Cancel: scopeId: string * jobId: JobId -> Async<Result<unit, JobTransitionError>>

    /// Disable a job — sets `Status = Disabled`. Stops dispatch
    /// without losing the schedule — a manual `TriggerOnce` included
    /// (ruling 12). Admins re-enable via a separate
    /// `Enable` call.
    abstract Disable: scopeId: string * jobId: JobId -> Async<Result<unit, JobTransitionError>>

    /// Re-enable a disabled job. No-op when the job is already
    /// `Active`. Reactivates `NextRunAt` recomputation on the next
    /// scheduler tick (cron-triggered) or arms it for the next
    /// matching `OnEvent` (event-triggered).
    abstract Enable: scopeId: string * jobId: JobId -> Async<Result<unit, JobTransitionError>>

    /// Read job state by id. Returns `None` for unknown ids — does
    /// not throw. Used by the admin UI and by handlers that need to
    /// inspect their own definition.
    abstract Get: scopeId: string * jobId: JobId -> Async<JobDefinition option>

    /// Enumerate every job in the scope, ordered by `CreatedAt`
    /// ascending. Returns all states including `Cancelled`.
    abstract ListJobs: scopeId: string -> Async<JobDefinition list>

    /// Enumerate the jobs of `handler` scheduled under `shardKey` in the
    /// scope, ordered by `CreatedAt` ascending, all states including
    /// `Cancelled`: what a caller asking after one kind of job under one key
    /// reads, at the cost of what that key holds rather than of every job
    /// in the scope. A job registered with no `ShardKey` is under no key
    /// and never listed here.
    abstract ListJobsUnderKey: scopeId: string * handler: string * shardKey: string -> Async<JobDefinition list>

    /// Read the most recent `count` run history rows for a job.
    /// Newest first. Powers the admin UI's per-job history panel.
    abstract GetRecentRuns: scopeId: string * jobId: JobId * count: int -> Async<JobRun list>

    /// Fire a job immediately, regardless of its `Trigger`. The
    /// scheduler enqueues an attempt with
    /// `TriggerSource.ScheduledManually byUserId`. Cron-triggered
    /// jobs continue on their schedule; event-triggered jobs
    /// continue to react to events; manual fires are additive.
    /// Answers `Error`, and dispatches nothing, when the job is unknown
    /// (`TriggerError.JobNotFound`), `Cancelled` (`JobCancelled`) or
    /// `Disabled` (`JobDisabled`), and when the scheduler is stopping
    /// (`SchedulerStopping`). Every scheduler the contract pack runs against
    /// refuses all four the same way.
    abstract TriggerOnce: scopeId: string * jobId: JobId * byUserId: UserId -> Async<Result<unit, TriggerError>>

    /// Notify the scheduler that an event was written to
    /// `IEventStore`. The scheduler matches it against every
    /// registered `OnEvent` job in the same scope and dispatches
    /// matching ones immediately. Idempotency: an event redelivered
    /// to the scheduler will dispatch the matching jobs again — the
    /// caller is responsible for de-duplicating events upstream
    /// (the in-process scheduler is wired via `HookedEventStore` so
    /// a single write maps to a single notify).
    abstract NotifyEventWritten: scopeId: string * eventType: string * eventId: System.Guid -> Async<unit>

// ─── the carried scope, persisted with the job ───────────────────────
//
// A job's scope is persisted as a string (`JobDefinition.ScopeId`, rule 1:
// identity by value), and the dispatch that runs it happens later, in
// another request or none, possibly in another process. So "this job's
// scope was resolver-minted" has to be written down WITH the definition,
// and the resolver's full `StorageScope` with it, for the scheduler to
// hand the same scope back when the job runs.
//
// It rides the definition's `Tags` under a reserved `_platform.scope.`
// prefix rather than a new `JobDefinition` field: the record is persisted
// by every job store and crosses the job-admin wire, and a field would
// retype its constructor for every store and decoder in the ecosystem.
//
// What rides there is ONE opaque token the platform's `ScopeCarrier` issued
// for this job (`CarriedScopeToken.fs`), not plain strings: strings would
// treat the job store as trusted — a party that could write definitions
// could write them and claim any container and persistence for the job's
// scope id. The token closes that: a store writer can delete or corrupt it (the job
// runs anonymous) or copy a genuine one from another job (the purpose, the
// job's scope id and job id, refuses it), and cannot write one. Both
// schedulers — the in-process default and a companion outside the server
// tier — stamp and redeem through this one module, so there is one
// carrier, not two. The string `Schedule` still strips the prefix, so a
// registration that arrives over the wire cannot even present a token.
//
// A definition persisted with the earlier three plain tags and no token runs
// anonymous: those tags are no longer read, and nothing released ever wrote
// them.

/// Why a scheduler refused to re-issue an existing job's carried scope
/// (`IJobScopeReissue`).
[<RequireQualifiedAccess>]
type ScopeReissueError =
    /// The scope offered does not own the job's shard: it is the anonymous
    /// scope, or a scope resolved for another shard. Checked before the job
    /// is read, so a refusal says nothing about whether the job exists.
    | ScopeDoesNotOwnJob of resolvedScopeId: string * jobScopeId: string
    /// No job with this id exists in this scope.
    | JobNotFound of scopeId: string * jobId: JobId
    /// The scheduler does not re-issue carried scopes (it is not an
    /// `IJobScopeReissue`). The job keeps the token it was scheduled with.
    | Unsupported
    /// The carrier could not seal the token, or the job store refused the
    /// write. The job keeps the token it had.
    | Failed of reason: string

/// The carried scope of a scheduled job: the token a
/// typed `Schedule` persists on the definition's tags, and the scope a
/// dispatch of the definition runs under. Public so a scheduler outside the
/// platform's server tier stamps and redeems exactly as the in-process
/// default does; every function takes the platform's `ScopeCarrier`, which
/// no caller can construct over key material of its own.
[<RequireQualifiedAccess>]
module CarriedJobScope =

    /// The reserved tag prefix. Every key under it is the scheduler's.
    [<Literal>]
    let Prefix = "_platform.scope."

    /// The tag the carried-scope token rides under.
    [<Literal>]
    let TokenTag = "_platform.scope.token"

    /// The purpose a job's token is issued and redeemed for: the job's
    /// scope id and job id, so a token copied onto another job — or onto
    /// the same job id in another scope — redeems nothing.
    let purpose (scopeId: string) (jobId: JobId) : CarriedScopePurpose =
        CarriedScopePurpose.ScheduledJob(scopeId, jobId)

    /// Remove every reserved key — what the string `Schedule` does to a
    /// caller's tags, so no registration can claim a scope it lacks.
    let strip (tags: Map<string, string>) : Map<string, string> =
        if isNull (box tags) then
            Map.empty
        else
            tags
            |> Map.filter (fun key _ -> not (key.StartsWith(Prefix, StringComparison.Ordinal)))

    /// The tags the typed `Schedule` persists for job `jobId`: the
    /// caller's, stripped, plus a token carrying `scope` when it is a
    /// resolved one. The anonymous scope carries nothing — it runs
    /// anonymous whichever way it came. `Error` when the carrier could not
    /// seal; the scheduler refuses the job rather than drop its scope.
    let stamp
        (carrier: ScopeCarrier)
        (scope: ResolvedScope)
        (jobId: JobId)
        (tags: Map<string, string>)
        : Result<Map<string, string>, string> =
        let stripped = strip tags

        carrier.Issue(scope, purpose scope.ScopeId jobId)
        |> Result.map (fun token ->
            match token with
            | None -> stripped
            | Some token -> stripped |> Map.add TokenTag token)

    /// The scope a dispatch of this definition runs under: the scope its
    /// token carries, re-minted by the platform, when the token redeems for
    /// this job; otherwise the anonymous scope. A missing, altered, foreign
    /// or re-purposed token is anonymous, never a guess.
    let ofDefinition (carrier: ScopeCarrier) (definition: JobDefinition) : ResolvedScope =
        let token =
            if isNull (box definition.Tags) then
                None
            else
                Map.tryFind TokenTag definition.Tags

        carrier.RedeemOrAnonymous(token, purpose definition.ScopeId definition.JobId)

    /// `true` when `scope` owns the shard `scopeId`: a resolved scope for
    /// that same shard. The anonymous scope owns none — re-issuing it would
    /// only strip a job's scope, and it is never a re-issue's to grant.
    let owns (scope: ResolvedScope) (scopeId: string) : bool =
        not scope.IsAnonymous
        && String.Equals(scope.ScopeId, scopeId, StringComparison.Ordinal)

    /// `definition` with its token re-issued for `scope`: the
    /// caller's tags kept, the previous token (valid, foreign, expired or
    /// absent) replaced by one the carrier issues now for this job. Refused
    /// unless `scope` owns the job's shard, so a re-issue can never move a
    /// job's scope across shards, nor clear one. What both schedulers run
    /// inside their `IJobScopeReissue`, so there is one re-issue, not two.
    let reissue
        (carrier: ScopeCarrier)
        (scope: ResolvedScope)
        (definition: JobDefinition)
        : Result<JobDefinition, ScopeReissueError> =
        if not (owns scope definition.ScopeId) then
            Error(ScopeReissueError.ScopeDoesNotOwnJob(scope.ScopeId, definition.ScopeId))
        else
            stamp carrier scope definition.JobId definition.Tags
            |> Result.mapError ScopeReissueError.Failed
            |> Result.map (fun tags -> { definition with Tags = tags })

/// A scheduler that carries a resolved scope through the
/// platform's `ScopeCarrier`. Composition binds the deployment's carrier
/// (over its DataProtection key ring) into the scheduler it composes or
/// adopts, so a job scheduled under a resolved scope runs under it after a
/// restart. A scheduler nothing has bound uses a carrier of its own
/// (`ScopeCarrier.ephemeral`): it re-mints within its own lifetime, and a
/// job it scheduled runs anonymous after a restart.
type IScopeCarrierBinding =
    /// Bind the carrier this scheduler stamps and redeems job scopes with.
    abstract BindScopeCarrier: carrier: ScopeCarrier -> unit

// ─── re-issuing an existing job's carried scope ──────────────────────
//
// A job recovered by its idempotency key keeps the token it was first
// issued, by design: "submitting twice = the job runs once" must not let a
// second submission change what the first one runs as. That leaves a job
// scheduled before its caller could carry a scope (an anonymous token, or
// none), or one whose token was sealed by a carrier that is gone (an
// ephemeral carrier across a restart), running anonymous forever — the only
// repair was to delete the job and schedule another.
//
// Re-issuing is the repair, as an explicit act rather than a side effect of
// `Schedule`. The scope it re-issues is a `ResolvedScope`, which only the
// platform's scope resolution mints — never a string — and it is refused
// unless that scope owns the job's shard (`CarriedJobScope.owns`), so it can
// neither move a job's scope to another shard nor promote one. A capability
// interface beside `IScopeCarrierBinding`, not a new `IJobScheduler` member,
// because it belongs to the schedulers that carry scopes; reach it through
// `JobScopeReissue.reissue`, which answers `Unsupported` for a scheduler that
// does not, so a caller can say so instead of assuming the job moved.

/// A scheduler that can re-issue an existing job's carried scope.
/// Implemented by the in-process default and the Quartz companion, and
/// forwarded by the SDK's scheduler decorators.
type IJobScopeReissue =
    /// Re-issue job `jobId`'s carried-scope token under `scope`, so its next
    /// dispatch runs under `scope` on `JobContext.Scope`. Every other field of
    /// the definition is untouched. Refused with `ScopeDoesNotOwnJob` when
    /// `scope` is anonymous or resolved for another shard than `scopeId`,
    /// before the job is read; `JobNotFound` when no such job exists there.
    abstract ReissueScope:
        scope: ResolvedScope * scopeId: string * jobId: JobId -> Async<Result<unit, ScopeReissueError>>

/// Re-issue through whatever scheduler the deployment composed.
[<RequireQualifiedAccess>]
module JobScopeReissue =

    /// `scheduler`'s `IJobScopeReissue.ReissueScope`, or `Unsupported` when
    /// the scheduler does not re-issue carried scopes.
    let reissue
        (scheduler: IJobScheduler)
        (scope: ResolvedScope)
        (scopeId: string)
        (jobId: JobId)
        : Async<Result<unit, ScopeReissueError>> =
        match box scheduler with
        | :? IJobScopeReissue as reissuing -> reissuing.ReissueScope(scope, scopeId, jobId)
        | _ -> async { return Error ScopeReissueError.Unsupported }

/// A scheduler that can say whether it reconciles external hand-offs: drives
/// a run its handler handed off (`JobResult.HandedOff`) to its terminal
/// status. Composition asks a scheduler it ADOPTED rather than constructed,
/// under `ServerConfig.ExternalCompute = FeatureMode.Enabled`, and warns at
/// compose time when the answer is no, since every hand-off would then wait
/// forever. Implemented by the Quartz companion; a scheduler that does not
/// implement it is not asked.
type IExternalHandOffReconciler =
    /// Whether this scheduler was composed with an external compute
    /// dispatcher, so it reconciles the runs its handlers hand off.
    abstract ReconcilesExternalHandOffs: bool

// ─── compose-time scheduled-job declarations ──────────────────────────
//
// A `ServerModule` or `ServerApp` carries declarations of recurring /
// event-driven jobs it wants the SDK to register + schedule for it at
// compose time. The compose pipeline (`ComposeJobs.registerScheduledJobDeclarations`)
// iterates these after the `IJobScheduler` singleton is built and
// applies the same `RegisterHandler` + `Schedule` shape the SDK already
// uses for its own internal handlers (`DataIngestionJobHandler`,
// `OAuthRefreshJobHandler`, etc.) — without forcing module authors to
// resolve `IJobScheduler` themselves after `Build`.
//
// Portability: this is a server-side declaration type only — it
// carries an `IJobHandler` instance, not a value, so it does not cross
// the Fable boundary. The persisted shape on disk is still
// `JobDefinition` per portability rule 1.

/// Compose-time declaration of a job the SDK should register +
/// schedule for the declaring module / app. Mirrors the fields of
/// `JobRegistration` minus the per-scope `ScopeId` (the compose
/// pipeline fans out across `Scopes` — empty list defaults to
/// `["_platform"]`). Construct via `ScheduledJobDeclaration.create`
/// + the fluent `with*` helpers; the record fields are public so
/// callers needing the full shape can also construct directly.
type ScheduledJobDeclaration = {
    /// Logical handler name. Passed verbatim to
    /// `IJobScheduler.RegisterHandler` and stamped onto the persisted
    /// `JobDefinition.Handler`. Modules should namespace this against
    /// their module id (`"sales.daily-rollup"`, not just `"daily-rollup"`)
    /// so cross-module name clashes are caught at registration time.
    HandlerName: string
    /// The handler implementation registered against `HandlerName`.
    /// Stateless between invocations per portability rule 4.
    Handler: IJobHandler
    /// When the job runs — `CronTrigger` / `OnEvent` / `Manual`.
    Trigger: Trigger
    /// Pre-serialised payload string handed to every dispatch
    /// attempt. Empty for parameter-less jobs (the SDK's existing
    /// internal handlers use empty payloads). Handlers serialise via
    /// `ToolUp.Remoting.Json.SystemTextJson.FableConverters` to keep the persisted
    /// shape Fable-compatible.
    Payload: string
    /// Scopes to schedule the job under. Empty defaults to
    /// `["_platform"]` — the conventional reserved scope the SDK's
    /// own internal handlers run under. Modules that want per-tenant
    /// fan-out at compose time enumerate active scopes explicitly
    /// (the SDK does not yet enumerate tenants automatically; a
    /// dynamic-scope follow-up would replace this with a thunk).
    Scopes: string list
    /// Idempotency token controlling re-registration on process
    /// restart. `None` (the default) auto-builds a stable key from
    /// `("module-" + HandlerName + "-" + scopeId)` with a one-year
    /// TTL, so a restart with the same declaration is a no-op (the
    /// existing job definition is returned). Override only when the
    /// caller needs a non-default TTL or a custom key shape.
    Idempotency: IdempotencyKey option
    /// Per-job retry policy. Defaults to `JobRetryPolicy.defaults`
    /// (3 attempts, 30s/30min backoff, no dead-letter destination)
    /// — sufficient for most analytical jobs that fail because of
    /// transient resource pressure and recover inside the half-hour
    /// window.
    RetryPolicy: JobRetryPolicy
    /// Affinity hint for distributed scheduler companions
    /// (portability rule 5). The in-process default ignores it; an
    /// Akka cluster-sharded scheduler routes jobs with the same
    /// `ShardKey` to the same node so they execute serially.
    ShardKey: string option
    /// Scheduling-granularity contract (portability rule 6). The
    /// in-process default supports `Minute` only; `Second` is
    /// rejected at `Schedule` with `ScheduleError.PrecisionUnsupported`.
    Precision: JobPrecision
    /// Free-form metadata the scheduler ignores; admin UIs and
    /// downstream telemetry can read it.
    Tags: Map<string, string>
}

module ScheduledJobDeclaration =
    /// Default constructor — `Minute` precision, no payload, empty
    /// `Scopes` (compose defaults to `["_platform"]`), no
    /// idempotency override (compose auto-builds a stable per-scope
    /// key), default retry policy, no shard-key, no tags. Refine via
    /// the `with*` helpers below.
    let create (handlerName: string) (handler: IJobHandler) (trigger: Trigger) : ScheduledJobDeclaration = {
        HandlerName = handlerName
        Handler = handler
        Trigger = trigger
        Payload = ""
        Scopes = []
        Idempotency = None
        RetryPolicy = JobRetryPolicy.defaults
        ShardKey = None
        Precision = JobPrecision.Minute
        Tags = Map.empty
    }

    let withPayload (payload: string) (d: ScheduledJobDeclaration) : ScheduledJobDeclaration = {
        d with
            Payload = payload
    }

    let withScopes (scopes: string list) (d: ScheduledJobDeclaration) : ScheduledJobDeclaration = {
        d with
            Scopes = scopes
    }

    let withIdempotency (key: IdempotencyKey) (d: ScheduledJobDeclaration) : ScheduledJobDeclaration = {
        d with
            Idempotency = Some key
    }

    let withRetryPolicy (policy: JobRetryPolicy) (d: ScheduledJobDeclaration) : ScheduledJobDeclaration = {
        d with
            RetryPolicy = policy
    }

    let withShardKey (shardKey: string) (d: ScheduledJobDeclaration) : ScheduledJobDeclaration = {
        d with
            ShardKey = Some shardKey
    }

    let withPrecision (precision: JobPrecision) (d: ScheduledJobDeclaration) : ScheduledJobDeclaration = {
        d with
            Precision = precision
    }

    let withTags (tags: Map<string, string>) (d: ScheduledJobDeclaration) : ScheduledJobDeclaration = {
        d with
            Tags = tags
    }

    /// Register + schedule ONE declaration against a live scheduler —
    /// the per-declaration body `ComposeJobs.registerScheduledJobDeclarations`
    /// runs at compose time, lifted here so the DI-deferred
    /// form below reaches the identical registration path instead of
    /// re-implementing it. Behaviour is unchanged: `RegisterHandler`
    /// (idempotent at the scheduler), `Scopes = []` defaulted to
    /// `["_platform"]`, a stable `module-{handlerName}-{scopeId}`
    /// idempotency key (one-year TTL) so a restart returns the existing
    /// `JobId`, and a `Warn` — never a throw — on a failed `Schedule`.
    let registerWith (scheduler: IJobScheduler) (logger: ILogger) (declaration: ScheduledJobDeclaration) : unit =
        scheduler.RegisterHandler(declaration.HandlerName, declaration.Handler)

        let scopes =
            if List.isEmpty declaration.Scopes then
                [ ScopeKey.PlatformContainer ]
            else
                declaration.Scopes

        for scopeId in scopes do
            let idempotency =
                match declaration.Idempotency with
                | Some key -> Some key
                | None ->
                    Some {
                        Key = sprintf "module-%s-%s" declaration.HandlerName scopeId
                        TtlSeconds = 60 * 60 * 24 * 365
                    }

            let registration: JobRegistration = {
                ScopeId = scopeId
                Handler = declaration.HandlerName
                Payload = declaration.Payload
                Trigger = declaration.Trigger
                Idempotency = idempotency
                RetryPolicy = declaration.RetryPolicy
                ShardKey = declaration.ShardKey
                Precision = declaration.Precision
                CreatedBy = ScopeKey.PlatformContainer
                Tags = declaration.Tags |> Map.add "source" "compose-time"
            }

            let result = scheduler.Schedule registration |> Async.RunSynchronously

            match result with
            | Ok _ -> ()
            | Error err ->
                logger.Warn(
                    sprintf "[Phase 9b.B] Failed to schedule %s in scope %s: %A" declaration.HandlerName scopeId err
                )

// ─── DI-deferred scheduled-job declarations ──────────────────────────
//
// `ScheduledJobDeclaration.Handler` is a **constructed** `IJobHandler`,
// which a compose root can only supply when the handler's dependencies
// are already in hand. Companion composition is **lazy-DI**: the store,
// the scheduler, a metric registry and the like are only resolvable from
// the *built* `IServiceProvider`, long after the declaration list is
// assembled. Three in-tree companions (model-fit, DSR, fact-base coherence)
// each hand-rolled the same startup `IHostedService` to bridge that gap; this
// makes the bridge substrate so the fourth (reactive fact recomputation) and every later
// one declare instead of hand-roll.
//
// **Additive by construction (GP 11).** `ScheduledJobDeclaration` is
// untouched — no field added, none retyped, no helper resigned — so every
// existing declaration, every direct record construction, and every
// `ComposeJobs.registerScheduledJobDeclarations` call compiles and
// behaves exactly as before. The deferred form is a *second, separate*
// declaration type that RESOLVES to the first; both converge on
// `ScheduledJobDeclaration.registerWith`, so a deferred job is registered
// and scheduled by the identical code path as an eager one.
//
// **Why not eager construction at end-of-compose?** It would work only
// for handlers whose dependencies are registered instances; anything
// resolved through a DI factory (the fact tier's `IFactStore` is built
// from `IBlobStorage` + `IEventStore` at first use) is not constructible
// at that point without forcing an early `BuildServiceProvider`, which
// duplicates singletons and is the documented ASP.NET Core anti-pattern.
// Deferring to `IHostedService.StartAsync` resolves from the *one* real
// container, after every companion has registered.

/// A `ScheduledJobDeclaration` whose handler (and any other
/// DI-dependent field) is produced from the built `IServiceProvider`
/// rather than supplied at compose time. Register with
/// `DeferredScheduledJobDeclaration.hostedService`.
type DeferredScheduledJobDeclaration = {
    /// Produce the concrete declaration from the built provider. Called
    /// once, at `IHostedService.StartAsync`, on the container every
    /// request-time consumer also resolves from.
    Resolve: IServiceProvider -> ScheduledJobDeclaration
}

module DeferredScheduledJobDeclaration =

    /// The general form — resolve the whole declaration from the provider.
    let create (resolve: IServiceProvider -> ScheduledJobDeclaration) : DeferredScheduledJobDeclaration = {
        Resolve = resolve
    }

    /// The common form — a fixed `handlerName` + `trigger` with only the
    /// handler resolved from DI. Refine the resolved declaration with the
    /// ordinary `ScheduledJobDeclaration.with*` helpers by composing them
    /// into `create` instead.
    let ofHandler
        (handlerName: string)
        (trigger: Trigger)
        (handler: IServiceProvider -> IJobHandler)
        : DeferredScheduledJobDeclaration =
        create (fun sp -> ScheduledJobDeclaration.create handlerName (handler sp) trigger)

    /// An `IHostedService` that, at startup, resolves each deferred
    /// declaration against the built provider and registers + schedules
    /// it through `ScheduledJobDeclaration.registerWith`. `label` names
    /// the composing feature in the diagnostic emitted when the
    /// deployment has no scheduler (`JobScheduler = NoJobScheduler`) —
    /// declarations are dead code there, which is a config mismatch, not
    /// a crash. An empty list registers nothing and logs nothing.
    let hostedService
        (label: string)
        (declarations: DeferredScheduledJobDeclaration list)
        (sp: IServiceProvider)
        : Microsoft.Extensions.Hosting.IHostedService =
        { new Microsoft.Extensions.Hosting.IHostedService with
            member _.StartAsync(_ct) =
                if not (List.isEmpty declarations) then
                    let logger = sp.GetService(typeof<ILogger>) :?> ILogger

                    match sp.GetService(typeof<IJobScheduler>) with
                    | :? IJobScheduler as scheduler ->
                        for deferred in declarations do
                            ScheduledJobDeclaration.registerWith scheduler logger (deferred.Resolve sp)
                    | _ ->
                        logger.Warn(
                            sprintf
                                "[Phase 623] %s declared %d deferred scheduled job(s) but JobScheduler = NoJobScheduler — none were registered. Pair with JobScheduler = InProcessJobScheduler (or a distributed scheduler companion)."
                                label
                                declarations.Length
                        )

                System.Threading.Tasks.Task.CompletedTask

            member _.StopAsync(_ct) =
                System.Threading.Tasks.Task.CompletedTask
        }