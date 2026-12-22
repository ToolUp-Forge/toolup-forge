// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.Platform.Tests.Support.ProviderFaults

open System
open System.Net.Http
open System.Threading
open System.Threading.Tasks
open ToolUp.Platform.Secrets

// A provider call whose transport fails, for the cases that hold a companion to
// the outcome its own code was written to produce.
//
// `Async.AwaitTask` raises a faulted task's `AggregateException`, so a `with`
// branch that type-tests the provider's exception never fires on that path.
// Each such case drives a REAL code path, over a handler whose task faults with
// the provider's exception, and fails when the exception escapes. The unwrap
// itself is pinned in the Platform pack; each companion family's pack links
// this file and holds its own companions.

/// A transport whose every send faults its task with `fault ()` — what a
/// refused connection, a DNS failure or a reset socket does to `HttpClient`.
type FaultingHandler(fault: unit -> exn) =
    inherit HttpMessageHandler()
    let mutable sends = 0
    member _.Sends = sends

    override _.SendAsync(_request: HttpRequestMessage, _ct: CancellationToken) : Task<HttpResponseMessage> =
        Interlocked.Increment &sends |> ignore
        Task.FromException<HttpResponseMessage>(fault ())

/// Every key holds a value, so a flow gets past its credential read and
/// reaches the network.
type AnySecretStore() =
    interface ISecretStore with
        member _.GetSecret(_scope, key) = async { return Some("value-of-" + key) }
        member _.SetSecret(_scope, _key, _value) = async { return Ok() }
        member _.DeleteSecret(_scope, _key) = async { return Ok() }
        member _.ListKeys(_scope) = async { return [] }

let refused () : exn =
    HttpRequestException("connection refused")

let clientOver (handler: HttpMessageHandler) = new HttpClient(handler)

/// Run `work`; an exception that escapes it is the defect these
/// cases find, reported as such rather than as an unexplained test error.
let orEscaped (work: Async<'T>) : Async<Result<'T, string>> = async {
    match! Async.Catch work with
    | Choice1Of2 value -> return Ok value
    | Choice2Of2 ex -> return Error(sprintf "the failure ESCAPED as %s: %s" (ex.GetType().Name) ex.Message)
}