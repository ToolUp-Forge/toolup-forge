// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

namespace ToolUp.Facts

open System
open System.Text.Json
open Microsoft.Extensions.DependencyInjection
open ToolUp.Platform
open ToolUp.Platform.BlobStorage
open ToolUp.Platform.Infra
open ToolUp.Platform.Grounding
open ToolUp.Platform.Jobs
open ToolUp.Platform.Compose
open ToolUp.Remoting.Json.SystemTextJson

// ─── Delegated tables compacted on a schedule ────────────────────────
//
// `DelegatedFactStore.Compact` writes the blocks a series read of a delegated
// table is cheap with, and no commit ever does. A composition declares when
// the call is made; this file holds the declaration, the job that makes it,
// and the ask a commit makes for the job.
//
// A scope has one after-commit job, reused, and at most one run of it pending.
// The bound is a request blob: an ask that finds one asks for no run, and the
// run deletes it BEFORE it reads any table's head. So a commit that found the
// request in place had landed before the run reads, and is in what it copies,
// and a commit that lands after the deletion asks again.

/// When a composition's delegated tables are compacted
/// (`FactsComposeOptions.DelegateCompaction`): when `DelegatedFactStore.Compact`
/// writes the blocks a series read of a delegated table reads.
[<RequireQualifiedAccess>]
type DelegateCompactionSchedule =
    /// After a delegated table commits, in the scope of the commit. At most
    /// one compaction of a scope is pending, and its failure is the job's own:
    /// it never reaches the commit that asked for it.
    | AfterCommit
    /// On a recurring trigger (`CronTrigger` or `ZonedCronTrigger`), in the
    /// scope each declared principal resolves to.
    | OnCadence of cadence: Trigger * principals: DeclaredPrincipal list
    /// Never by the composition, for the reason given: the host makes the
    /// call itself, or its tables are not read as series.
    | NotScheduled of reason: string

/// Payload of a `DelegateCompactionJob.CompactedType` event: what one run of
/// the compaction job did in the event's scope.
type DelegateTablesCompactedEvent = {
    /// The job whose run it was.
    JobId: JobId
    /// The run's attempt, from 1.
    Attempt: int
    /// What the call copied, removed and skipped.
    Report: DelegateCompactionReport
}

/// The one pending compaction of a scope.
type internal DelegateCompactionRequest = {
    /// When it was asked for.
    RequestedAt: DateTime
    /// Unique to each write, so every write of the request mints a new etag
    /// on a store that mints etags from the content.
    Nonce: string
}

/// The request blob that bounds a scope to one pending compaction.
module internal DelegateCompactionRequest =

    /// Where a scope's request sits.
    [<Literal>]
    let Name = "_delegate-tables/compaction/requested.json"

    /// How long a request stands for a run that has not started. One older
    /// belongs to a process that stopped before its run began.
    let lapse = TimeSpan.FromHours 1.0

    /// Whether the caller is to ask for a run: `false` when a run that has not
    /// started will read what the caller committed. A request that cannot be
    /// read or written bounds nothing, so the run is asked for.
    let claim (storage: IBlobStorage) (clock: unit -> DateTime) (scopeId: string) : Async<bool> = async {
        let now = clock ()

        match! TaggedBlob.tryGet<DelegateCompactionRequest> storage scopeId Name with
        | Error _ -> return true
        | Ok { Value = Some pending } when (now - pending.RequestedAt).Duration() < lapse -> return false
        | Ok read ->
            let request = {
                RequestedAt = now
                Nonce = TaggedBlob.nonce ()
            }

            match! TaggedBlob.put storage scopeId Name request read.Over with
            // Another commit asked in between: its run starts after this
            // commit landed.
            | Ok TaggedBlob.Moved -> return false
            | Ok(TaggedBlob.Landed _)
            | Error _ -> return true
    }

    /// Take the request away, so the next commit asks again.
    let clear (storage: IBlobStorage) (scopeId: string) : Async<Result<unit, string>> = storage.Delete(scopeId, Name)

/// Checks of a declared schedule.
[<RequireQualifiedAccess>]
module internal DelegateCompactionSchedule =

    /// Why the schedule cannot be composed, if it cannot.
    let malformed (schedule: DelegateCompactionSchedule) : string option =
        let parsed (expression: string) (timeZone: string option) =
            match CronExpression.tryParseIn expression timeZone with
            | Ok _ -> None
            | Error reason -> Some(sprintf "the cadence '%s' does not parse: %s" expression reason)

        match schedule with
        | DelegateCompactionSchedule.AfterCommit -> None
        | DelegateCompactionSchedule.NotScheduled reason when String.IsNullOrWhiteSpace reason ->
            Some "NotScheduled needs its reason"
        | DelegateCompactionSchedule.NotScheduled _ -> None
        | DelegateCompactionSchedule.OnCadence(_, []) ->
            Some "a cadence needs a declared principal: each one resolves to a scope whose tables are compacted"
        | DelegateCompactionSchedule.OnCadence(CronTrigger expression, _) -> parsed expression None
        | DelegateCompactionSchedule.OnCadence(ZonedCronTrigger(expression, timeZone), _) ->
            parsed expression (Some timeZone)
        | DelegateCompactionSchedule.OnCadence((OnEvent _ | Manual), _) ->
            Some
                "a cadence is a CronTrigger or a ZonedCronTrigger; to compact when a delegated table commits, declare AfterCommit"

/// The job that compacts a scope's delegated tables, and the ask a commit
/// makes for it.
[<RequireQualifiedAccess>]
module DelegateCompactionJob =

    /// The scheduler handler name.
    [<Literal>]
    let HandlerName = "_facts.delegate-compaction"

    /// `ModuleEvent.EventType` of the event a run that copied, removed or
    /// skipped anything writes in its scope, under `FactEvents.SourceModule`.
    /// A run that found nothing to do writes none.
    [<Literal>]
    let CompactedType = "DelegateTablesCompacted"

    /// The principal a commit fires the job as.
    [<Literal>]
    let internal Actor = "fact-delegate-compaction"

    let private registrationOf (scopeId: string) (key: string) (trigger: Trigger) : JobRegistration = {
        ScopeId = scopeId
        Handler = HandlerName
        Payload = ""
        Trigger = trigger
        Idempotency =
            Some {
                Key = key
                TtlSeconds = 60 * 60 * 24 * 365
            }
        RetryPolicy = JobRetryPolicy.defaults
        ShardKey = None
        Precision = JobPrecision.Minute
        CreatedBy = Actor
        Tags = Map.ofList [ "origin", Actor ]
    }

    /// The scope's one after-commit job, reused by every commit.
    let internal afterCommitRegistration (scopeId: string) : JobRegistration =
        registrationOf scopeId ("delegate-compaction-" + scopeId) Trigger.Manual

    /// The scope's job on `cadence`. The cadence is part of its key, so a
    /// changed one is scheduled rather than coalesced onto the earlier job.
    let internal cadenceRegistration (scopeId: string) (cadence: Trigger) : JobRegistration =
        registrationOf scopeId (sprintf "delegate-compaction-%s-%A" scopeId cadence) cadence

    let private changed (report: DelegateCompactionReport) =
        report.Written > 0 || report.Removed > 0 || not report.Skipped.IsEmpty

    /// The first few of what was skipped, and how many more.
    let private skippedText (skipped: string list) =
        let named = skipped |> List.truncate 5 |> String.concat "; "

        match skipped.Length - 5 with
        | more when more > 0 -> sprintf "%s; and %d more" named more
        | _ -> named

    /// Why a run on a recurring trigger the composition no longer declares
    /// does nothing.
    let private superseded (schedule: DelegateCompactionSchedule) (trigger: Trigger) : string option =
        match trigger, schedule with
        | (CronTrigger _ | ZonedCronTrigger _), DelegateCompactionSchedule.OnCadence(declared, _) when
            trigger = declared
            ->
            None
        | (CronTrigger _ | ZonedCronTrigger _), _ ->
            Some(
                sprintf
                    "nothing was compacted: this job runs on %A, which FactsComposeOptions.DelegateCompaction no longer declares; cancel it"
                    trigger
            )
        | _ -> None

    /// The job under `schedule`: `compact` the job's scope, and report what it
    /// did. Anything skipped fails the attempt, so the scheduler retries it,
    /// and a retry copies only what is still missing.
    let internal handler
        (schedule: DelegateCompactionSchedule)
        (storage: IBlobStorage)
        (events: IEventStore)
        (compact: ResolvedScope -> Async<DelegateCompactionReport>)
        (clock: unit -> DateTime)
        (logger: ILogger)
        : IJobHandler =
        let record (ctx: JobContext) (report: DelegateCompactionReport) = async {
            logger.Info(
                sprintf
                    "[DelegateCompaction] scope %s: %d table(s), %d range(s) copied, %d block(s) written, %d removed, %d skipped"
                    ctx.ScopeId
                    report.Tables
                    report.Ranges
                    report.Written
                    report.Removed
                    report.Skipped.Length
            )

            if changed report then
                let payload: DelegateTablesCompactedEvent = {
                    JobId = ctx.JobId
                    Attempt = ctx.Attempt
                    Report = report
                }

                let write =
                    EventStore.writeOrRaise events {
                        Id = Guid.NewGuid()
                        OccurredAt = clock ()
                        ScopeId = ctx.ScopeId
                        SourceModule = FactEvents.SourceModule
                        EventType = CompactedType
                        Payload = JsonSerializer.Serialize(payload, PlatformJson.options)
                    }

                match! Async.Catch write with
                | Choice1Of2() -> ()
                | Choice2Of2 ex ->
                    logger.Warn(
                        sprintf
                            "[DelegateCompaction] scope %s: the run's report was not recorded (%s)"
                            ctx.ScopeId
                            ex.Message
                    )
        }

        { new IJobHandler with
            member _.Execute ctx = async {
                match superseded schedule ctx.Trigger with
                | _ when ctx.Scope.IsAnonymous && ctx.ScopeId <> ResolvedScope.AnonymousScopeId ->
                    return
                        JobResult.PermanentFailure(
                            sprintf
                                "delegate compaction job %O is registered under '%s' but carries no resolver-minted scope, so it was refused"
                                ctx.JobId
                                ctx.ScopeId
                        )
                | Some reason -> return JobResult.SuccessWithWarning reason
                | None ->
                    // Before any table is read: a commit that asks for nothing
                    // because the request stands must be in what this run reads.
                    // A retry leaves alone a request made since for a later run.
                    if schedule = DelegateCompactionSchedule.AfterCommit && ctx.Attempt = 1 then
                        match! DelegateCompactionRequest.clear storage ctx.ScopeId with
                        | Ok() -> ()
                        | Error reason ->
                            logger.Warn(
                                sprintf
                                    "[DelegateCompaction] scope %s: its request was not taken away (%s), so commits ask for no run until it lapses"
                                    ctx.ScopeId
                                    reason
                            )

                    let! report = compact ctx.Scope
                    do! record ctx report

                    match report.Skipped with
                    | [] -> return JobResult.Success
                    | skipped ->
                        return
                            JobResult.TransientFailure(
                                sprintf
                                    "%d range(s) or table(s) were not compacted: %s"
                                    skipped.Length
                                    (skippedText skipped)
                            )
            }
        }

    /// Registers the job's handler with the composed scheduler at startup and,
    /// for a cadence, schedules the job in the scope `resolve` answers for each
    /// declared principal. What cannot be scheduled is logged at Warning.
    let internal hostedService
        (schedule: DelegateCompactionSchedule)
        (resolve: IServiceProvider -> DeclaredPrincipal -> Async<Result<ResolvedScope, string>>)
        (sp: IServiceProvider)
        : Microsoft.Extensions.Hosting.IHostedService =
        let start = async {
            let logger = sp.GetRequiredService<ILogger>()

            match ServiceComposition.tryService<IJobScheduler> sp with
            | None ->
                logger.Warn "[DelegateCompaction] no IJobScheduler is composed, so no delegated table is compacted"
            | Some scheduler ->
                let store = sp.GetRequiredService<DelegatedFactStore>()

                scheduler.RegisterHandler(
                    HandlerName,
                    handler
                        schedule
                        (sp.GetRequiredService<IBlobStorage>())
                        (sp.GetRequiredService<IEventStore>())
                        store.Compact
                        (fun () -> DateTime.UtcNow)
                        logger
                )

                match schedule with
                | DelegateCompactionSchedule.OnCadence(cadence, principals) ->
                    for principal in principals do
                        match! resolve sp principal with
                        | Error reason -> logger.Warn(sprintf "[DelegateCompaction] not scheduled: %s" reason)
                        | Ok scope ->
                            match! scheduler.Schedule(scope, cadenceRegistration scope.ScopeId cadence) with
                            | Ok _ -> ()
                            | Error e ->
                                logger.Warn(
                                    sprintf "[DelegateCompaction] not scheduled in scope %s: %A" scope.ScopeId e
                                )
                | DelegateCompactionSchedule.AfterCommit
                | DelegateCompactionSchedule.NotScheduled _ -> ()
        }

        { new Microsoft.Extensions.Hosting.IHostedService with
            member _.StartAsync ct =
                Async.StartAsTask(start, cancellationToken = ct) :> Threading.Tasks.Task

            member _.StopAsync _ = Threading.Tasks.Task.CompletedTask
        }

    /// `inner`, asking for one compaction of the scope a table in `tableIds`
    /// committed in: when the delivery or the request in progress completes,
    /// else at once. The commit has landed by then and its result is `inner`'s;
    /// a refusal on the path is logged at Warning and goes no further.
    let internal decorate
        (tableIds: Set<string>)
        (storage: IBlobStorage)
        (scheduler: unit -> IJobScheduler option)
        (accessor: unit -> Microsoft.AspNetCore.Http.IHttpContextAccessor option)
        (clock: unit -> DateTime)
        (logger: ILogger)
        (inner: IFactTableWriter)
        : IFactTableWriter =

        /// Fires the scope's job. A job an earlier commit scheduled is fired
        /// again: the request, not the key, is what bounds the runs.
        let fire (jobs: IJobScheduler) (scope: ResolvedScope) : Async<Result<unit, string>> = async {
            match! jobs.Schedule(scope, afterCommitRegistration scope.ScopeId) with
            | Error e -> return Error(sprintf "the scheduler refused the job (%A)" e)
            | Ok(Scheduled jobId | Coalesced jobId) ->
                let! fired = jobs.TriggerOnce(scope.ScopeId, jobId, UserId Actor)

                return
                    fired
                    |> Result.mapError (fun e ->
                        sprintf "job %O's trigger was refused (%s)" jobId (TriggerError.message e))
        }

        let refused (scope: ResolvedScope) (reason: string) =
            logger.Warn(sprintf "[DelegateCompaction] scope %s was not compacted: %s" scope.ScopeId reason)

        let guarded (scope: ResolvedScope) (work: Async<unit>) = async {
            match! Async.Catch work with
            | Choice1Of2() -> ()
            | Choice2Of2 ex -> refused scope ex.Message
        }

        let ask (scope: ResolvedScope) =
            guarded
                scope
                (async {
                    match scheduler () with
                    | None -> refused scope "no IJobScheduler is composed"
                    | Some jobs ->
                        let! claimed = DelegateCompactionRequest.claim storage clock scope.ScopeId

                        if claimed then
                            let! fired = Async.Catch(fire jobs scope)

                            let failure =
                                match fired with
                                | Choice1Of2(Ok()) -> None
                                | Choice1Of2(Error reason) -> Some reason
                                | Choice2Of2 ex -> Some ex.Message

                            match failure with
                            | None -> ()
                            | Some reason ->
                                // No run will take the request away, so the
                                // next commit must be free to ask.
                                let! _ = DelegateCompactionRequest.clear storage scope.ScopeId
                                refused scope reason
                })

        let flush (pending: CommitUnit.Pending<ResolvedScope>) (_: ResolvedScope) = async {
            for _, scope in pending.Items() |> List.distinctBy fst do
                do! ask scope
        }

        let pendingOfUnit = CommitUnit.pendingOfUnit accessor logger flush

        { new FactTableWriterDecorator(inner) with
            override _.Commit(scope, runId) = async {
                let! result = inner.Commit(scope, runId)

                match result with
                | Ok commit when tableIds.Contains commit.Watermark.TableId ->
                    do!
                        guarded
                            scope
                            (async {
                                match pendingOfUnit () with
                                | Some pending -> pending.Add(scope.ScopeId, scope)
                                | None -> do! ask scope
                            })
                | _ -> ()

                return result
            }
        }
        :> IFactTableWriter