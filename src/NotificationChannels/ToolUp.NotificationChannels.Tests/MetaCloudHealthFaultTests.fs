// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.NotificationChannels.Tests.MetaCloudHealthFaultTests

open Expecto
open ToolUp.Platform
open ToolUp.Platform.Infra
open ToolUp.Platform.Tests.Support.ProviderFaults

// The Meta Cloud readiness probe over a transport that refuses: retryable, so
// Degraded, never an exception that escapes the probe.

let private healthTests =
    testList "Meta WhatsApp readiness probe" [

        testCaseAsync "an unreachable Graph API is Degraded (retryable), not Unhealthy"
        <| async {
            let settings = {
                ToolUp.Platform.NotificationChannels.WhatsApp.MetaCloud.MetaWhatsAppSettings.create "106540352242922" with
                    EndpointOverride = Some "https://graph.test.invalid"
            }

            let probe =
                ToolUp.Platform.NotificationChannels.WhatsApp.MetaCloudHealth.createWith
                    (AnySecretStore())
                    settings
                    (new FaultingHandler(refused))

            match! probe.Check() with
            | HealthChecks.Degraded message -> Expect.stringContains message "unreachable" "the network branch"
            | other -> failtestf "expected Degraded, got %A" other
        }
    ]

let tests =
    testList "Phase 972 — provider exceptions seen through Async.AwaitTask" [ healthTests ]