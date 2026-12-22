// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.Scheduling.Tests.CalendarRenewalJobTests

open Expecto
open Microsoft.Extensions.DependencyInjection
open ToolUp.Platform
open ToolUp.Platform.Infra
open ToolUp.Platform.Config
open ToolUp.Platform.Jobs
open ToolUp.Platform.Compose
open ToolUp.Platform.Tests.Support.JobApiHarness

// The Google and Microsoft renewal jobs run under the tenant scopes a
// deployment lists. A deployment that composes the companion and declares
// nothing of its own gets the protection: each composition declares its handler.

/// A bridge the renewal compositions only close over; no member is called.
let private unusedBridge: ToolUp.Scheduling.ICalendarBridge.ICalendarBridge =
    { new ToolUp.Scheduling.ICalendarBridge.ICalendarBridge with
        member _.Kind = "unused"
        member _.Capabilities = failwith "not used"
        member _.LinkResource _ = failwith "not used"
        member _.UnlinkResource _ = failwith "not used"
        member _.Push(_, _, _) = failwith "not used"
        member _.Pull(_, _, _) = failwith "not used"
        member _.HandleWebhook(_, _) = failwith "not used"
    }

/// Applies a composed app's service configuration, as `ServerApp.run` does.
let private composedFrom (app: ServerApp) (services: IServiceCollection) =
    match ServerApp.serviceConfig app with
    | Some configure -> configure services |> ignore
    | None -> failtest "the composition registers nothing"

let private renewalCron = CronTrigger "0 * * * *"

let tests =
    testList "The job API schedules only handlers a caller may name" [
        testList "a companion's tenant-scoped job is stopped by a platform administrator only" [
            yield!
                companionJobCases
                    "the Google channel renewal"
                    ToolUp.Calendar.GoogleCalendarChannels.RenewalHandlerName
                    (composedFrom (
                        ServerApp.empty
                        |> ToolUp.Calendar.GoogleCalendarChannels.withChannelRenewal
                            unusedBridge
                            [ attackerTeam ]
                            renewalCron
                    ))
            yield!
                companionJobCases
                    "the Microsoft subscription renewal"
                    ToolUp.Calendar.MicrosoftGraphSubscriptions.RenewalHandlerName
                    (composedFrom (
                        ServerApp.empty
                        |> ToolUp.Calendar.MicrosoftGraphSubscriptions.withSubscriptionRenewal
                            unusedBridge
                            [ attackerTeam ]
                            renewalCron
                    ))
        ]
    ]