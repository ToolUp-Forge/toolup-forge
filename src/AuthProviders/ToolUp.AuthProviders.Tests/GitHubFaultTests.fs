// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.AuthProviders.Tests.GitHubFaultTests

open System
open System.Net
open System.Net.Http
open System.Net.Sockets
open System.Reflection
open System.Text
open System.Threading
open System.Threading.Tasks
open Expecto
open ToolUp.Platform
open ToolUp.Platform.ProviderExceptions
open ToolUp.Platform.Secrets
open ToolUp.Platform.Infra
open ToolUp.Platform.Tests.Support.ProviderFaults

// A GitHub call whose transport fails reports the failure its own code was written
// to report.

// ─── Red pins: transport failures that ESCAPED instead of classifying ───

let private githubTests =
    testList "GitHub (auth + data source)" [

        testCaseAsync "GitHubApi.getUser: a refused connection is NetworkError"
        <| async {
            use client = clientOver (new FaultingHandler(refused))

            match!
                orEscaped (ToolUp.AuthProviders.GitHubApi.getUser client "ua" "https://api.github.invalid" "tok")
            with
            | Ok(Error(ToolUp.AuthProviders.GitHubApi.NetworkError _)) -> ()
            | Ok other -> failtestf "expected NetworkError, got %A" other
            | Error escaped -> failtest escaped
        }

        testCaseAsync "GitHubApi.getPrimaryEmail: a refused connection is NetworkError"
        <| async {
            use client = clientOver (new FaultingHandler(refused))

            match!
                orEscaped (
                    ToolUp.AuthProviders.GitHubApi.getPrimaryEmail client "ua" "https://api.github.invalid" "tok"
                )
            with
            | Ok(Error(ToolUp.AuthProviders.GitHubApi.NetworkError _)) -> ()
            | Ok other -> failtestf "expected NetworkError, got %A" other
            | Error escaped -> failtest escaped
        }

        testCaseAsync "GitHubApi.checkOrgMembership: a refused connection is NetworkError"
        <| async {
            use client = clientOver (new FaultingHandler(refused))

            match!
                orEscaped (
                    ToolUp.AuthProviders.GitHubApi.checkOrgMembership
                        client
                        "ua"
                        "https://api.github.invalid"
                        "tok"
                        "acme"
                )
            with
            | Ok(Error(ToolUp.AuthProviders.GitHubApi.NetworkError _)) -> ()
            | Ok other -> failtestf "expected NetworkError, got %A" other
            | Error escaped -> failtest escaped
        }

        testCaseAsync "GitHubOAuth.exchangeCode: a refused connection is the 'could not reach' error"
        <| async {
            use client = clientOver (new FaultingHandler(refused))

            let config =
                ToolUp.AuthProviders.GitHubOAuth.GitHubOAuthAppConfig.create "client-id" [ "read:user" ]

            match!
                orEscaped (
                    ToolUp.AuthProviders.GitHubOAuth.exchangeCode
                        client
                        (AnySecretStore())
                        config
                        "code"
                        "https://app/cb"
                )
            with
            | Ok(Error message) ->
                Expect.stringContains message "could not reach the GitHub token endpoint" "the transport branch"
                Expect.stringContains message "connection refused" "the provider's own message, not the wrapper's"
            | Ok(Ok _) -> failtest "a refused connection reported success"
            | Error escaped -> failtest escaped
        }
    ]

let tests =
    testList "Phase 972 — provider exceptions seen through Async.AwaitTask" [ githubTests ]