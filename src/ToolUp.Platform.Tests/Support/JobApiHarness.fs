// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.Platform.Tests.Support.JobApiHarness

open System
open System.Collections.Concurrent
open Microsoft.AspNetCore.Http
open Microsoft.Extensions.DependencyInjection
open Expecto
open ToolUp.Platform
open ToolUp.Platform.Config
open ToolUp.Platform.Jobs
open ToolUp.Platform.Compose
open ToolUp.Platform.Config.TeamManagement
open ToolUp.Platform.Infra

// The job API driven over a scheduler that records what reaches it, for a
// caller of a chosen role, and the cases a companion's tenant-scoped job is
// held to: composed with no declaration of the deployment's own, it is stopped
// by a platform administrator only. A companion family's pack links this file
// and binds `companionJobCases` to its own composition.

/// A scheduler that records what reaches it.
type RecordingScheduler() =
    let jobs = ConcurrentDictionary<JobId, JobDefinition>()
    let triggered = ConcurrentQueue<string * JobId>()
    let scheduled = ConcurrentQueue<JobRegistration>()
    let transitions = ConcurrentQueue<string * string * JobId>()

    member _.Scheduled = List.ofSeq scheduled
    member _.Triggered = List.ofSeq triggered

    /// Every status transition that reached the scheduler: verb, scope, job.
    member _.Transitions = List.ofSeq transitions

    /// Seed a job as if a registration had already been stored.
    member _.Seed(scopeId: string, handler: string, payload: string) : JobId =
        let id = Guid.NewGuid()

        jobs[id] <- {
            JobId = id
            ScopeId = scopeId
            Handler = handler
            Payload = payload
            Trigger = Manual
            Idempotency = None
            RetryPolicy = JobRetryPolicy.defaults
            ShardKey = None
            Precision = Minute
            Status = JobStatus.Active
            CreatedAt = DateTime.UtcNow
            CreatedBy = "seed"
            NextRunAt = None
            LastRunAt = None
            LastRunStatus = None
            LastRunError = None
            ConsecutiveFailures = 0
            Tags = Map.empty
            LastRunWarning = None
        }

        id

    interface IJobScheduler with
        member _.RegisterHandler(_, _) = ()
        member _.RegisterHandlerAsync(_, _) = async { return Ok() }

        member this.Schedule(scope: ResolvedScope, registration: JobRegistration) =
            (this :> IJobScheduler).Schedule {
                registration with
                    ScopeId = scope.ScopeId
            }

        member this.Schedule(registration: JobRegistration) = async {
            scheduled.Enqueue registration
            let id = this.Seed(registration.ScopeId, registration.Handler, registration.Payload)
            return Ok(Scheduled id)
        }

        member _.Cancel(scopeId, jobId) = async {
            transitions.Enqueue("cancel", scopeId, jobId)
            return Ok()
        }

        member _.Disable(scopeId, jobId) = async {
            transitions.Enqueue("disable", scopeId, jobId)
            return Ok()
        }

        member _.Enable(scopeId, jobId) = async {
            transitions.Enqueue("enable", scopeId, jobId)
            return Ok()
        }

        member _.Get(scopeId, jobId) = async {
            match jobs.TryGetValue jobId with
            | true, job when job.ScopeId = scopeId -> return Some job
            | _ -> return None
        }

        member _.ListJobs(scopeId) = async {
            return jobs.Values |> Seq.filter (fun j -> j.ScopeId = scopeId) |> List.ofSeq
        }

        member this.ListJobsUnderKey(scopeId, handler, shardKey) = async {
            let! listed = (this :> IJobScheduler).ListJobs scopeId

            return
                listed
                |> List.filter (fun j -> j.Handler = handler && j.ShardKey = Some shardKey)
        }

        member _.GetRecentRuns(_, _, _) = async { return [] }

        member _.TriggerOnce(scopeId, jobId, _) = async {
            triggered.Enqueue(scopeId, jobId)
            return Ok()
        }

        member _.NotifyEventWritten(_, _, _) = async { return () }

let attackerTeam = "team-attacker"

/// A team store in which every member holds `role`: the caller passes the
/// job API's write gate exactly when `role` may write team config.
let teamStoreWith (role: TeamRole) : ITeamStore =
    { new ITeamStore with
        member _.GetMemberRole(_, _) = async { return Some role }
        member _.ListTeams() = failwith "not used"
        member _.GetTeam _ = failwith "not used"
        member _.CreateTeam(_, _) = failwith "not used"
        member _.DeleteTeam _ = failwith "not used"
        member _.AddMember(_, _, _) = failwith "not used"
        member _.RemoveMember(_, _) = failwith "not used"
        member _.ChangeMemberRole(_, _, _) = failwith "not used"
        member _.GetTeamsForUser _ = failwith "not used"
        member _.GetTeamMembers _ = failwith "not used"
        member _.GetActiveTeam _ = failwith "not used"
        member _.SetActiveTeam(_, _) = failwith "not used"
        member _.SetArchived(_, _) = failwith "not used"
        member _.PurgeTeam _ = failwith "not used"
        member _.PurgeUser _ = failwith "not used"
    }

let jobApiFor (access: AccessContext) (scheduler: IJobScheduler) (configure: IServiceCollection -> unit) : JobApi =
    let services = ServiceCollection()
    services.AddSingleton<AccessContext>(access) |> ignore
    services.AddSingleton<IJobScheduler>(scheduler) |> ignore
    services.AddSingleton<ITeamStore>(teamStoreWith TeamRole.Admin) |> ignore
    configure services
    let ctx = DefaultHttpContext() :> HttpContext
    ctx.RequestServices <- services.BuildServiceProvider()
    JobApiHandler.jobApi ctx

/// An admin of the attacker team: a member-scoped caller who passes the
/// job API's write gate.
let teamAdmin = AccessContexts.teamMember "mallory" attackerTeam

let platformAdmin = {
    teamAdmin with
        PlatformRole = Some PlatformRole.PlatformAdmin
}

/// Each of the three stop-and-start verbs, by the name the scheduler records.
let verbs: (string * (JobApi -> Guid -> Async<Result<unit, string>>)) list = [
    "cancel", (fun api jobId -> api.Cancel jobId)
    "disable", (fun api jobId -> api.Disable jobId)
    "enable", (fun api jobId -> api.Enable jobId)
]

/// The cases for one companion's tenant-scoped job: its handler, and the
/// companion composed with no declaration of the deployment's own.
let companionJobCases (family: string) (handler: string) (compose: IServiceCollection -> unit) : Test list = [
    for verb, call in verbs do
        testCaseAsync $"a team admin cannot {verb} {family} job in a deployment declaring nothing"
        <| async {
            let scheduler = RecordingScheduler()
            let jobId = scheduler.Seed(attackerTeam, handler, "")
            let api = jobApiFor teamAdmin scheduler compose
            let! answered = call api jobId

            Expect.equal
                answered
                (Error JobApiHandler.ProtectedHandlerRefusal)
                "the companion declared its handler protected"

            Expect.isEmpty scheduler.Transitions "nothing reached the scheduler"
        }

        testCaseAsync $"a platform administrator can {verb} {family} job"
        <| async {
            let scheduler = RecordingScheduler()
            let jobId = scheduler.Seed(attackerTeam, handler, "")
            let api = jobApiFor platformAdmin scheduler compose
            let! answered = call api jobId
            Expect.isOk answered "a platform administrator manages the job"
            Expect.equal scheduler.Transitions [ verb, attackerTeam, jobId ] "the transition ran once, in scope"
        }

    testCase $"{family} cannot also be declared wire-schedulable"
    <| fun () ->
        let services = ServiceCollection()
        compose services

        Expect.throws
            (fun () -> JobApiHandler.declareWireSchedulable handler services |> ignore)
            "the companion's protected handler is refused as wire-schedulable"
]