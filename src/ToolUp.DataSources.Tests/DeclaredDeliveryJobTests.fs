// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.DataSources.Tests.DeclaredDeliveryJobTests

open Expecto
open ToolUp.Platform
open ToolUp.Platform.Infra
open ToolUp.Platform.Config
open ToolUp.DataSources.Common
open ToolUp.Platform.Tests.Support.JobApiHarness

// The declared-delivery watch runs under the tenant scopes a deployment lists.
// A deployment that composes it and declares nothing of its own gets the
// protection: the composition declares its handler.

let tests =
    testList "The job API schedules only handlers a caller may name" [
        testList "a companion's tenant-scoped job is stopped by a platform administrator only" [
            yield!
                companionJobCases "the declared-delivery watch" DeclaredDelivery.WatchJobHandlerName (fun services ->
                    DeclaredDelivery.withDeclaredDataSources
                        ServerConfig.defaults
                        { Principals = []; Sources = [] }
                        DeclaredDelivery.DefaultWatchPoll
                        services
                    |> ignore)
        ]
    ]