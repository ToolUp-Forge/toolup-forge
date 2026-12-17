// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

namespace ToolUp.Platform.Compose

open ToolUp.Platform

open System
open System.Diagnostics
open System.Threading
open System.Threading.Tasks
open Microsoft.AspNetCore.Builder
open Microsoft.AspNetCore.Http
open Microsoft.Extensions.DependencyInjection
open Microsoft.Extensions.Hosting

// ─── IServerHost — the host abstraction ──────────────────────────────
//
// Surfaced by `SDK.Server.compose`. Both the long-running Kestrel
// default and serverless host adapters (`ToolUp.Hosts.AwsLambda`,
// `ToolUp.Hosts.AzureFunctions`, `ToolUp.Hosts.GoogleCloudFunctions`)
// drive the same configured pipeline through this seam:
//
//   - `ServerApp.run` (and the companion `run` helpers that remain) call `RunBlocking()` — today's Kestrel
//     `app.Run()` behaviour, returns the process exit code.
//
//   - Serverless host adapters resolve the `IServerHost` from the
//     composition root, call `Host.StartAsync()` once at cold-start
//     to fire `IHostedService` registrations (no-op when the
//     deployment opts into `ServerConfig.ServerlessHost = ServerlessHost`
//     and `compose` gates background services off), then invoke
//     `Invoke ctx` per cloud invocation to drive the request
//     pipeline against an adapter-built `HttpContext`, in a request
//     scope of its own.
//
// The interface keeps the surface minimal: every adapter only needs
// `App` (escape hatch — the configured `WebApplication`), `Host` (the
// underlying `IHost` — every adapter starts it once at cold-start),
// `RunBlocking` (Kestrel default), and `Invoke` (per-request driver
// for serverless hosts).

/// Host abstraction returned by `SDK.Server.compose`. Both the
/// long-running Kestrel host and serverless host adapters drive the
/// same configured request pipeline through this seam.
type IServerHost =
    /// The configured `WebApplication`. Populated for the
    /// `ProcessProfile = AllInOne | WebOnly | DispatcherOnly` shapes.
    /// `None` for `ProcessProfile = WorkerOnly` — that shape builds a
    /// generic `IHost` via `Host.CreateApplicationBuilder()` with no
    /// Kestrel listener, and `Invoke` raises because worker silos
    /// serve no HTTP traffic.
    abstract App: WebApplication option

    /// The `IHost` backing this server. Always populated.
    /// `WebApplication` extends `IHost`, so the AllInOne / WebOnly /
    /// DispatcherOnly shapes expose the same instance through both
    /// `App` and `Host`; the `WorkerOnly` shape exposes only `Host`.
    abstract Host: IHost

    /// Run the host. Blocks until shutdown (Ctrl+C, SIGTERM, or
    /// `IHostApplicationLifetime.StopApplication`). Returns the
    /// process exit code — today always `0` because process-fatal
    /// exceptions escape earlier and the runtime sets a non-zero
    /// code on its own. Called by `ServerApp.run` and every per-companion
    /// `run` that remains. The
    /// Kestrel default; serverless host adapters do NOT call this.
    abstract RunBlocking: unit -> int

    /// Drive the configured request pipeline against an adapter-built
    /// `HttpContext`. Used by serverless host adapters
    /// (`ToolUp.Hosts.AwsLambda`, `ToolUp.Hosts.AzureFunctions`,
    /// `ToolUp.Hosts.GoogleCloudFunctions`): the adapter builds or
    /// receives an `HttpContext` for the cloud provider's invocation,
    /// calls `Invoke`, then writes the populated `HttpContext.Response`
    /// back to the provider's response shape. Returns the pipeline's
    /// completion `Task`.
    ///
    /// Each call runs in its own request scope, as a Kestrel request
    /// does: `RequestServices` is a fresh scope of the app's container and
    /// the app's `IHttpContextAccessor` reads `ctx`, so a scoped service
    /// (the caller's `AccessContext` among them) is resolved for this
    /// call only. When the task completes, `RequestServices` are the
    /// caller's again and the scope is disposed; the response the pipeline
    /// wrote stays on `ctx`. The caller does not set `RequestServices`
    /// itself. A call made from inside another request leaves that
    /// request's context and accessor alone.
    ///
    /// The adapter is responsible for calling `Host.StartAsync()`
    /// once at cold-start so any non-Kestrel `IHostedService`s
    /// (transactional dispatcher, audit replicator) start. A
    /// `ServerlessHost = ServerlessHost` deployment gates every
    /// background service off so `StartAsync` is effectively free
    /// — the call still happens for the ASP.NET Core internals that
    /// need a started host (logger factory, config root).
    ///
    /// Throws `System.InvalidOperationException` when `App` is
    /// `None` (worker-only silo with no HTTP pipeline).
    abstract Invoke: HttpContext -> Task

// ─── Default Kestrel-shape IServerHost implementation ────────────────
//
// Constructed by `SDK.Server.compose` when the deployment uses the
// default `ServerlessHost = KestrelHost` (or any `ProcessProfile`
// that builds a `WebApplication`). Wraps the built `WebApplication`
// and a deferred-request-delegate thunk that produces the pipeline
// `RequestDelegate` on first call to `Invoke`.

[<AutoOpen>]
module ServerHost =

    /// Run `pipeline` for `ctx` in a request scope from `scopes`, with
    /// `accessor` (when the app registers one) reading `ctx`. When the
    /// pipeline completes, the caller's `RequestServices` are put back and
    /// the accessor reads nothing, before the scope is disposed. The
    /// accessor is left alone when it already reads `ctx` (a host that
    /// runs its own ASP.NET Core pipeline and registers the accessor).
    let private invokeInRequestScope
        (scopes: IServiceScopeFactory)
        (accessor: IHttpContextAccessor option)
        (pipeline: RequestDelegate)
        (ctx: HttpContext)
        : Task =
        task {
            use scope = scopes.CreateAsyncScope()
            let callerServices = ctx.RequestServices

            let unset =
                accessor
                |> Option.filter (fun a -> not (obj.ReferenceEquals(a.HttpContext, ctx)))

            try
                ctx.RequestServices <- scope.ServiceProvider
                unset |> Option.iter (fun a -> a.HttpContext <- ctx)
                do! pipeline.Invoke ctx
            finally
                ctx.RequestServices <- callerServices
                unset |> Option.iter (fun a -> a.HttpContext <- null)
        }

    /// Start `run` on an execution context of its own, keeping the current
    /// trace. Assigning the accessor clears the context it read before for
    /// every flow that shares it, so a call made from inside another
    /// request must not share that request's flow.
    let private onItsOwnFlow (run: unit -> Task) : Task =
        let activity = Activity.Current

        let start () =
            Task.Run(
                Func<Task>(fun () ->
                    Activity.Current <- activity
                    run ())
            )

        if ExecutionContext.IsFlowSuppressed() then
            start ()
        else
            use _ = ExecutionContext.SuppressFlow()
            start ()

    /// Build a default `IServerHost` over a configured `WebApplication`.
    /// The `RequestDelegate` is built lazily on first `Invoke` so the
    /// Kestrel-only path (which never calls `Invoke`) pays nothing.
    /// `runBlocking` is the thunk that calls `app.Run()` — held as
    /// a parameter so tests can inject a non-blocking variant.
    let createWebHost (app: WebApplication) (runBlocking: unit -> int) : IServerHost =
        // Built once and reused by every invocation. `lazy` is thread-safe
        // by default.
        let pipeline =
            lazy ((app :> Microsoft.AspNetCore.Builder.IApplicationBuilder).Build())

        let scopes = lazy (app.Services.GetRequiredService<IServiceScopeFactory>())

        let accessor =
            lazy (app.Services.GetService<IHttpContextAccessor>() |> Option.ofObj)

        { new IServerHost with
            member _.App = Some app

            member _.Host = app :> IHost

            member _.RunBlocking() = runBlocking ()

            member _.Invoke(ctx: HttpContext) : Task =
                let run () =
                    invokeInRequestScope scopes.Value accessor.Value pipeline.Value ctx

                match accessor.Value |> Option.bind (fun a -> Option.ofObj a.HttpContext) with
                | Some outer when not (obj.ReferenceEquals(outer, ctx)) -> onItsOwnFlow run
                | _ -> run ()
        }

    /// Build a worker-only `IServerHost` over a configured
    /// `IHost` (no `WebApplication`, no HTTP pipeline). Used by
    /// `ProcessProfile.WorkerOnly` — `Invoke` throws,
    /// `App` returns `None`, `RunBlocking` runs the host until
    /// shutdown.
    let createWorkerHost (host: IHost) (runBlocking: unit -> int) : IServerHost =
        { new IServerHost with
            member _.App = None

            member _.Host = host

            member _.RunBlocking() = runBlocking ()

            member _.Invoke(_ctx: HttpContext) : Task =
                raise (
                    System.InvalidOperationException(
                        "IServerHost.Invoke is not supported on a worker-only host (ProcessProfile = WorkerOnly). "
                        + "Worker silos serve no HTTP traffic; route HTTP requests at a sibling WebOnly silo."
                    )
                )
        }

// `Hosting` (background-work placement) and `ProcessProfileGate` (the
// HTTP-pipeline question) live in `Server/Compose/Hosting.fs` (earlier in
// the compile chain) so every Compose helper can use them. This file's contribution is the
// IServerHost interface + `createWebHost` / `createWorkerHost` builders
// — only consumed by `SDK.Server.compose`'s tail.