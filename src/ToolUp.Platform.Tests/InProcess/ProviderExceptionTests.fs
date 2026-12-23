// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.Platform.Tests.InProcess.ProviderExceptionTests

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

// ─── Phase 972 — provider exception matches see through Async.AwaitTask ───
//
// `Async.AwaitTask` raises a faulted task's `AggregateException`, so a
// `with` branch that type-tests the provider's exception never fires on that
// path. Each pin drives a REAL code path, an `HttpClient` call over a handler
// whose task faults with the provider's exception, and asserts the outcome
// the code was written to produce. Before Phase 972 every pin was red: the
// failure either fell to a generic branch (the wrong outcome) or escaped the
// function as an `AggregateException`. The shared unwrap and the platform's
// own token endpoint are held here; each companion's paths are held in its
// family's pack, over the same faults (`Support/ProviderFaults.fs`).

// ─── The shared pattern ────────────────────────────────────────────────

let private patternTests =
    testList "ProviderException — the shared unwrap" [

        test "a bare provider exception matches exactly as `:?` would" {
            match HttpRequestException "down" :> exn with
            | ProviderException(h: HttpRequestException) -> Expect.equal h.Message "down" "the same exception"
            | _ -> failtest "an unwrapped exception must match"
        }

        test "it sees through AggregateException (what Async.AwaitTask raises)" {
            let wrapped =
                async {
                    try
                        let! _ = Task.FromException<int>(HttpRequestException "down") |> Async.AwaitTask
                        return None
                    with ex ->
                        return Some ex
                }
                |> Async.RunSynchronously
                |> Option.get

            Expect.isTrue (wrapped :? AggregateException) "premise: AwaitTask raises the AggregateException"

            match wrapped with
            | ProviderException(h: HttpRequestException) -> Expect.equal h.Message "down" "the inner exception"
            | _ -> failtest "the wrapped provider exception must match"
        }

        test "it sees through nested aggregates and TargetInvocationException" {
            let inner = SocketException(10061) :> exn

            let wrapped =
                TargetInvocationException(AggregateException(AggregateException(inner))) :> exn

            match wrapped with
            | ProviderException(s: SocketException) -> Expect.isTrue (obj.ReferenceEquals(s, inner)) "the same object"
            | _ -> failtest "the doubly wrapped exception must match"

            Expect.isTrue (obj.ReferenceEquals(unwrap wrapped, inner)) "unwrap answers the provider's exception"
        }

        test "it answers the first cause of the annotated type, and only that type" {
            let wrapped =
                AggregateException(TimeoutException "first", HttpRequestException "second") :> exn

            match wrapped with
            | ProviderException(h: HttpRequestException) -> Expect.equal h.Message "second" "found past a sibling"
            | _ -> failtest "a later cause of the type must match"

            match wrapped with
            | ProviderException(_: SocketException) -> failtest "no cause is a SocketException"
            | _ -> ()

            Expect.equal
                (causes wrapped |> List.map (fun e -> e.GetType().Name))
                [ "TimeoutException"; "HttpRequestException" ]
                "causes lists both, in order"
        }

        test "an empty aggregate is its own cause" {
            let empty = AggregateException() :> exn
            Expect.equal (causes empty) [ empty ] "never empty"
        }
    ]

let private oauthTests =
    testList "OAuth token endpoints" [

        testCaseAsync "ProviderOAuthFlow.httpPost (every provider's token POST) reports NetworkError"
        <| async {
            use client = clientOver (new FaultingHandler(refused))

            match!
                orEscaped (
                    ProviderOAuthFlow.httpPost client "https://oauth.provider.invalid/token" [ "grant_type", "x" ]
                )
            with
            | Ok(Error(NetworkError message)) ->
                Expect.stringContains message "connection refused" "the provider's own message"
            | Ok other -> failtestf "expected NetworkError, got %A" other
            | Error escaped -> failtest escaped
        }
    ]

[<Tests>]
let tests =
    testList "Phase 972 — provider exceptions seen through Async.AwaitTask" [ patternTests; oauthTests ]