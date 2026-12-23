// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.DataSources.Tests.Tests.ProviderFaultTests

open Expecto
open ToolUp.Platform
open ToolUp.Platform.Infra
open ToolUp.Platform.Tests.Support.ProviderFaults

// A connector's token endpoint that cannot be reached is the typed
// `NetworkError`, never an exception that escapes the flow.

let tests =
    testList "Phase 972 — provider exceptions seen through Async.AwaitTask" [
        testList "GitHub (auth + data source)" [
            testCaseAsync "GitHubAppFlow: ExchangeCode and Revoke report NetworkError on a refused connection"
            <| async {
                use client = clientOver (new FaultingHandler(refused))

                let flow =
                    ToolUp.DataSources.GitHubAppFlow.create
                        client
                        (AnySecretStore())
                        (ToolUp.DataSources.GitHubAppFlow.GitHubAppFlowConfig.create [ "repo" ])

                let ctx = OAuthFlowContext.forDataSource "team-scope-1" "ds-1" None

                match! orEscaped (flow.ExchangeCode(ctx, "code", "https://app/cb", None)) with
                | Ok(Error(NetworkError _)) -> ()
                | Ok other -> failtestf "ExchangeCode: expected NetworkError, got %A" other
                | Error escaped -> failtest ("ExchangeCode: " + escaped)

                match! orEscaped (flow.Revoke(ctx, "refresh")) with
                | Ok(Error(NetworkError _)) -> ()
                | Ok other -> failtestf "Revoke: expected NetworkError, got %A" other
                | Error escaped -> failtest ("Revoke: " + escaped)
            }
        ]
        testList "OAuth token endpoints" [
            testCaseAsync "GoogleOAuthFlow: ExchangeCode and Revoke report NetworkError on a refused connection"
            <| async {
                use client = clientOver (new FaultingHandler(refused))

                let flow =
                    ToolUp.DataSources.GoogleOAuthFlow.create
                        client
                        (AnySecretStore())
                        None
                        ToolUp.DataSources.GoogleOAuthFlow.GoogleOAuthFlowConfig.analyticsReadonly

                let ctx = OAuthFlowContext.forDataSource "team-scope-1" "ds-1" None

                match! orEscaped (flow.ExchangeCode(ctx, "code", "https://app/cb", None)) with
                | Ok(Error(NetworkError _)) -> ()
                | Ok other -> failtestf "ExchangeCode: expected NetworkError, got %A" other
                | Error escaped -> failtest ("ExchangeCode: " + escaped)

                match! orEscaped (flow.Revoke(ctx, "refresh")) with
                | Ok(Error(NetworkError _)) -> ()
                | Ok other -> failtestf "Revoke: expected NetworkError, got %A" other
                | Error escaped -> failtest ("Revoke: " + escaped)
            }
        ]
    ]