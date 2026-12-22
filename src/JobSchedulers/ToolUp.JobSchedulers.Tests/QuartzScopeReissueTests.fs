// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.JobSchedulers.Tests.QuartzScopeReissueTests

open System
open Expecto
open ToolUp.Platform
open ToolUp.Platform.BlobStorage
open ToolUp.Platform.JobSchedulers
open ToolUp.Platform.JobSchedulers.QuartzScheduler
open ToolUp.Platform.Tests.Contracts
open ToolUp.Platform.Tests.Contracts.InMemoryBlobStorage
open ToolUp.Platform.Infra
open ToolUp.Platform.Config
open ToolUp.Platform.Scope
open ToolUp.Platform.Jobs
open ToolUp.Platform.Compose
open ToolUp.Platform.Testing

// The re-issue verb over the Quartz companion: a job's carried scope is
// re-stamped in place, and a scope that does not own its shard is refused.

let private silentChannel =
    { new INotificationChannel with
        member _.Publish(_, _) = async { return () }
        member _.Subscribe(_, _) = async { return Guid.NewGuid() }
        member _.Unsubscribe _ = async { return () }
    }

let private bindInto (scheduler: IJobScheduler) (carrier: ScopeCarrier) =
    (scheduler :?> IScopeCarrierBinding).BindScopeCarrier carrier

let private quartzSubject () : IJobScopeReissueContract.ReissueSubject =
    let blobs = InMemoryBlobStorage() :> IBlobStorage
    let events = InMemoryEventStore.InMemoryEventStore() :> IEventStore

    let quartzConfig = {
        QuartzConfig.defaults with
            SchedulerName = "toolup-reissue-" + Guid.NewGuid().ToString "N"
            StartScheduler = false
    }

    let companion =
        QuartzJobScheduler.create
            (JobStore.create blobs events)
            silentChannel
            ServerConfig.defaults
            quartzConfig
            Logger.silent
        |> Async.RunSynchronously

    {
        Scheduler = companion :> IJobScheduler
        Bind = bindInto companion
        Dispose =
            fun () ->
                (companion.QuartzScheduler.Shutdown false).AsTask()
                |> Async.AwaitTask
                |> Async.RunSynchronously
    }

let tests =
    testList "Phase 991.B — re-issuing a job's carried scope" [
        IJobScopeReissueContract.tests "QuartzJobScheduler" quartzSubject
    ]