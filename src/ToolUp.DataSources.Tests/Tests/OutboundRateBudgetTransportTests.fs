// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.DataSources.Tests.Tests.OutboundRateBudgetTransportTests

open System
open System.IO
open ToolUp.Platform
open ToolUp.Platform.Metrics
open ToolUp.Platform.Transport
open ToolUp.Platform.Tests.Contracts
open ToolUp.Platform.Tests.Contracts.IHttpTransportContract
open ToolUp.DataSources.Common
open ToolUp.Platform.Infra
open ToolUp.Platform.Infra.Metrics
open ToolUp.Platform.Audit

// `OutboundRateBudget.decorate` bound to the `IHttpTransport` contract over a
// stub transport, under a budget generous enough never to refuse, so what is
// proven is that the decorator passes the seam's promises through untouched.

/// The decorator's inner transport: resolves the URL against the base the
/// way a host adapter does, and raises on a refused connection.
let private stubTransport (server: StubServer) : IHttpTransport =
    { new IHttpTransport with
        member _.Send request = async {
            let wire: WireRequest = {
                Method = request.Method
                Url = string (Uri(StubBase, request.Url))
                Headers = request.Headers
                Body = request.Body
            }

            match server wire with
            | Some reply -> return reply
            | None -> return raise (IOException "connection refused (stub)")
        }
    }

let private noopLogger =
    { new ILogger with
        member _.Debug(_: string) = ()
        member _.Info(_: string) = ()
        member _.Warn(_: string) = ()
        member _.Error(_: string, _: exn option) = ()
    }

let private budgetedTransport (server: StubServer) : IHttpTransport =
    let window: RateLimitDescriptor = {
        Provider = "stub"
        ShortWindow = 10_000, TimeSpan.FromHours 1.0
        LongWindow = None
        FairnessMode = PerScope
    }

    let limiter =
        InProcessRateLimiter(
            [ window ],
            NoOpMetricsSink() :> IMetricsSink,
            NoOpAuditLog() :> IAuditLog,
            TimeSpan.FromSeconds 5.0,
            noopLogger
        )
        :> IRateLimiter

    let budget = {
        OutboundRateBudget.ofWindow window with
            MaxConcurrency = Some 2
    }

    OutboundRateBudget.decorate limiter TimeProvider.System budget "team-a" None (stubTransport server)

let tests =
    Expecto.Tests.testList "IHttpTransport bindings" [
        IHttpTransportContract.tests "OutboundRateBudget.decorate" budgetedTransport
    ]