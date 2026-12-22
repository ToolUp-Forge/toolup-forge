// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.Platform.Tests.InProcess.HttpBodyBindingHarness

open System
open System.Net
open System.Net.Http
open System.Text
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open Expecto
open Microsoft.AspNetCore.Builder
open Microsoft.AspNetCore.Hosting
open Microsoft.AspNetCore.TestHost
open Microsoft.Extensions.DependencyInjection
open Microsoft.Extensions.Hosting
open Giraffe
open ToolUp.Remoting.Json.SystemTextJson
open ToolUp.Platform
open ToolUp.Platform.Auth
open ToolUp.Platform.BlobStorage
open ToolUp.Platform.Infra.DataObjectStore
open ToolUp.Platform.Infra.EntityStore
open ToolUp.Platform.Infra.IEntityStore
open ToolUp.Platform.Tests.Contracts
open ToolUp.Remoting.Server.Http
open ToolUp.Platform.Infra
open ToolUp.Platform.Audit
open ToolUp.Platform.Compose

// The body-binding probes over a host.

/// The four bytes a client sends when it serialises an absent value and
/// posts it anyway. Written as a literal on purpose — round-tripping a
/// `None` through the serialiser would produce whatever the converters
/// happen to emit today, and the fixture is about the wire, not about
/// our own encoder.
let nullLiteral = "null"

let post (client: HttpClient) (path: string) (body: string) =
    let req =
        new HttpRequestMessage(
            HttpMethod.Post,
            path,
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        )

    client.SendAsync req |> Async.AwaitTask |> Async.RunSynchronously