// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.Platform.Tests.InProcess.ModelledFactComposition

open System
open System.Text
open System.Text.RegularExpressions
open Expecto
open Microsoft.Extensions.DependencyInjection
open Fuaran.Facts
open ToolUp.Platform
open ToolUp.Platform.BlobStorage
open ToolUp.Platform.Compose
open ToolUp.Platform.Infra
open ToolUp.Remoting.Json.SystemTextJson
open ToolUp.Platform.Tests
open ToolUp.Platform.Tests.Contracts
open ToolUp.Platform.Tests.Contracts.IModelledFactStoreContract.Fixtures
open ToolUp.Facts

// An observed draft beside a modelled one, and the composed services of a fact
// tier, for the core cases and for a fact store companion's own.

// ─── IModelledFactStore ──────────────────────────────────────────────
//
// Three halves.
//
// **The contract, over every store.** The `IModelledFactStoreContract` pack
// (publish, read and query parity), bound to the blob store over a
// conditional and a plain blob backend on every run, and to the Postgres
// store when a database is given.
//
// **Separation, both directions.** Observed and modelled records written
// into ONE blob scope: the observed store never answers a modelled record,
// the modelled store never answers an observed one, and a record of either
// kind planted where the other store keeps its records is a read fault in
// that store, never an answer. Over Postgres, the two stores' statements
// name disjoint tables, and the modelled store refuses to start over the
// observed store's table.
//
// **Composition.** The blob store is composed only on request, and the
// Postgres companion's builder replaces it whichever is composed first.
//
// Postgres's live half runs only under `TOOLUP_TEST_POSTGRES` (a connection
// string, set by CI's postgres-live job); unset, it is one Pending case. The
// always-run half needs no database: options, statement shapes and the
// compose seam.

/// An observed draft over the same subject, metric and week as `modelled`.
let observed (site: string) (metric: string) (week: int) (value: decimal) : FactDraft = {
    Subject = {
        Hierarchy = "site"
        Path = [ "north"; site ]
    }
    Metric = MetricRef metric
    Value = KernelFixtures.scalar value
    Period = KernelFixtures.period (weekStart week) (weekStart (week + 1)) None
    Method = Computed("rollup", "1", "p0")
    Evidence = {
        ResultRef = None
        InputHashes = [ hash 'd' ]
        TriggerRef = None
    }
    Confidence = None
    Disclosure = Disclosure.Surfaceable
}

// ─── Composition ─────────────────────────────────────────────────────

let servicesOf (app: ServerApp) : ServiceCollection * ServiceProvider =
    let services = ServiceCollection()

    services.AddSingleton<IBlobStorage>(InMemoryBlobStorage.InMemoryBlobStorage())
    |> ignore

    services.AddSingleton<IEventStore>(InMemoryEventStore.InMemoryEventStore())
    |> ignore

    match ServerApp.serviceConfig app with
    | Some cfg -> cfg services |> ignore
    | None -> ()

    services, services.BuildServiceProvider()

let registrations (services: ServiceCollection) =
    services
    |> Seq.filter (fun d -> d.ServiceType = typeof<IModelledFactStore>)
    |> Seq.length