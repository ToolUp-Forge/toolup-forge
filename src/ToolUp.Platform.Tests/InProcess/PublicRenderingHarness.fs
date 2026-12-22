// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.Platform.Tests.InProcess.PublicRenderingHarness

open System
open System.IO
open Expecto
open Giraffe.ViewEngine
open Microsoft.AspNetCore.Http
open Microsoft.Extensions.DependencyInjection
open ToolUp.Platform
open ToolUp.Platform.Auth
open ToolUp.Platform.Metrics
open ToolUp.Platform.Narrative
open ToolUp.PublicRendering
open ToolUp.Platform.Tests.Contracts
open ToolUp.Platform.Infra
open ToolUp.Platform.Infra.Metrics
open ToolUp.Platform.Config
open ToolUp.Platform.Scope
open ToolUp.Platform.Jobs
open ToolUp.Platform.Compose
open ToolUp.Platform.Testing
open ToolUp.Platform.Tests.Support

// A team application and its gated public pages on one pipeline, hosted through the
// SDK's own terminal, for the core cases and for the ones that sign a browser in.

// ─── Test-fixture wiring ────────────────────────────────────────────
//
// The canonical fixture lives as real `.md` files on disk under a
// temp directory. Each test that needs a clean fixture calls
// `mkFixture ()` to construct the temp tree + loader + API. The
// fixture is independent per call so contract tests can run in
// parallel without interfering.

let writeFile (path: string) (contents: string) =
    let dir = Path.GetDirectoryName path

    if not (Directory.Exists dir) then
        Directory.CreateDirectory dir |> ignore

    File.WriteAllText(path, contents)

// ─── Phase 988 — a RAG team app and gated SSR pages on one pipeline ──
//
// `RAGCompose.withRAG` and `PublicRenderingCompose.withPublicRendering`
// are both `ServerApp -> ServerApp` (Phase 80c), so one deployment can
// carry the AI team app and audience-gated SSR pages. These cases host
// that composition through the SDK's own terminal, `ServerApp.run`, on a
// loopback port, so the request pipeline under test is the real one —
// static files, the SPA shell fallback, scope resolution, surface
// enforcement and the router, in the order `compose` mounts them. A
// hand-assembled host would test a copy of that order, not the order.
//
// The deployment ships a client bundle (`PublicPath/index.html`), as
// every SPA deployment does in production. Before Phase 988 the SPA
// fallback ran ahead of the router and answered every extensionless GET
// with the shell, so no SSR slug — and none of the sign-in routes — was
// reachable once a bundle was present.

let shellMarker = "SPA-SHELL-988"

/// Captures the host's lifetime once it has started, so the test can
/// stop the host `ServerApp.run` blocks on.
type LifetimeCapture
    (
        lifetime: Microsoft.Extensions.Hosting.IHostApplicationLifetime,
        sink: Threading.Tasks.TaskCompletionSource<Microsoft.Extensions.Hosting.IHostApplicationLifetime>
    ) =
    interface Microsoft.Extensions.Hosting.IHostedService with
        member _.StartAsync _ =
            lifetime.ApplicationStarted.Register(fun () -> sink.TrySetResult lifetime |> ignore)
            |> ignore

            Threading.Tasks.Task.CompletedTask

        member _.StopAsync _ = Threading.Tasks.Task.CompletedTask

let freePort () =
    let listener = new Net.Sockets.TcpListener(Net.IPAddress.Loopback, 0)
    listener.Start()
    let port = (listener.LocalEndpoint :?> Net.IPEndPoint).Port
    listener.Stop()
    port

let ragStubFactory =
    { new ToolUp.AI.IAIProviderFactory with
        member _.Available = []
        member _.PlatformDescriptors = []
        member _.PlatformDescriptor = None
        member _.Resolve _ = async { return Error ToolUp.AI.NoProviderConfigured }
        member _.TryResolveByLabel(_, _) = async { return Error ToolUp.AI.NoProviderConfigured }
        member _.BuildPlatform(_, _, _) = None
    }

let ragStubProfile =
    { new ToolUp.Platform.Providers.IProviderProfile with
        member _.Get _ = async { return None }
        member _.Set(_, _) = async { return Ok() }
        member _.Clear _ = async { return () }
        member _.ResolveEntry(_, _, _) = async { return None }
        member _.SetEntryHealth(_, _, _) = async { return Ok() }
    }

let ragStubEmbedder =
    { new ToolUp.Platform.Infra.IEmbeddingProvider.IEmbeddingProvider with
        member _.GenerateEmbedding _ = async { return Array.zeroCreate 8 }

        member _.GenerateEmbeddings texts = async {
            return texts |> Seq.map (fun _ -> Array.zeroCreate<float32> 8) |> Seq.toArray
        }

        member _.ProviderId = "stub"
        member _.ModelId = "stub-model"
        member _.Dimensions = 8
    }

let coHostLayout (p: PublicPage) : XmlNode =
    html [] [ body [] [ str ("Title-" + p.Title) ] ]

/// The content tree: one page per audience the team app's readers meet.
let seedCoHostContent (root: string) =
    writeFile (Path.Combine(root, "pages/about.md")) "---\ntitle: about\nlayout: page\n---\n\nPublic."

    writeFile
        (Path.Combine(root, "pages/members.md"))
        "---\ntitle: members\nlayout: page\naudience: authenticated\n---\n\nMembers."

    writeFile
        (Path.Combine(root, "pages/editors.md"))
        "---\ntitle: editors\nlayout: page\naudience: scope:editor\n---\n\nEditors."

/// The client bundle a production SPA deployment ships.
let seedBundle (publicDir: string) =
    writeFile (Path.Combine(publicDir, "index.html")) ("<!doctype html><html><body>" + shellMarker + "</body></html>")
    writeFile (Path.Combine(publicDir, "main.js")) "console.log('bundle-988')"

/// The composition under test, before it is hosted: the team app's base
/// configuration and identity provider on the outer pipeline, RAG, the
/// interactive SSR sign-in, then PublicRendering — the documented order.
let coHostApp
    (auth: IAuthProvider)
    (signIn: ServerApp -> ServerApp)
    (port: int)
    (contentRoot: string)
    (publicDir: string)
    (extensions: ComposeExtensions)
    =
    let config = {
        ServerConfig.defaults with
            Port = port
            PublicPath = publicDir
            Surfaces = [ SurfaceProfile.individual; SurfaceProfile.team ]
            PublicRendering = EnabledPublicRendering(ContentRoot contentRoot)
            SecurityPosture = {
                ServerConfig.defaults.SecurityPosture with
                    // The team-mode boot preflight, answered the way a test
                    // deployment honestly can: no proxy in front, secrets in
                    // in-memory storage, SSE on the cookie, SameSite-only CSRF
                    // (the cases send no browser cookie), open team creation.
                    TrustForwardedHeaders = false
                    SseAuthMode = CookieRequired
            }
            RiskAcknowledgements = {
                ServerConfig.defaults.RiskAcknowledgements with
                    AcceptPlaintextSecretsWhenAuthRequired = true
                    AcceptSameSiteOnlyCsrfWhenAuthRequired = true
            }
            TeamCreationPolicy = AnyAuthenticatedUser
    }

    ServerApp.empty
    |> ServerApp.withConfig config
    |> ServerApp.withExtensions extensions
    |> ServerApp.withStorage (ToolUp.Platform.Testing.Fakes.standardBlobStorage ())
    |> ServerApp.withLogger Logger.silent
    |> ServerApp.withAuth auth
    |> ToolUp.RAG.RAGCompose.withRAG (
        ToolUp.RAG.RAGCompose.RagOptions.create ragStubFactory ragStubProfile ragStubEmbedder
    )
    |> signIn
    |> PublicRenderingCompose.withPublicRendering (
        PublicRenderingOptions.create ()
        |> PublicRenderingOptions.withLayout (LayoutName "page") coHostLayout
    )

/// Host the composition through `ServerApp.run` and hand `body` a client
/// on its port; the host is stopped, and the process-wide culture
/// `compose` sets is restored, whatever `body` does.
let withCoHost
    (build: int -> string -> string -> ComposeExtensions -> ServerApp)
    (body: Net.Http.HttpClient -> Async<unit>)
    =
    async {
        use contentFixture = TempDir.create "publicrendering-tests"
        let contentRoot = contentFixture.Path
        use publicFixture = TempDir.create "publicrendering-tests"
        let publicDir = publicFixture.Path
        seedCoHostContent contentRoot
        seedBundle publicDir
        let port = freePort ()

        let started =
            Threading.Tasks.TaskCompletionSource<Microsoft.Extensions.Hosting.IHostApplicationLifetime>(
                Threading.Tasks.TaskCreationOptions.RunContinuationsAsynchronously
            )

        let capture: ComposeExtensions = {
            ComposeExtensions.empty with
                ServiceConfig =
                    Some(fun services ->
                        services.AddSingleton<Microsoft.Extensions.Hosting.IHostedService>(fun sp ->
                            LifetimeCapture(
                                sp.GetRequiredService<Microsoft.Extensions.Hosting.IHostApplicationLifetime>(),
                                started
                            )
                            :> Microsoft.Extensions.Hosting.IHostedService)
                        |> ignore

                        services)
        }

        let app = build port contentRoot publicDir capture
        let culture = Globalization.CultureInfo.DefaultThreadCurrentCulture
        let uiCulture = Globalization.CultureInfo.DefaultThreadCurrentUICulture

        let running =
            Threading.Tasks.Task.Factory.StartNew(
                (fun () -> ServerApp.run app),
                Threading.Tasks.TaskCreationOptions.LongRunning
            )

        try
            let! first =
                Threading.Tasks.Task.WhenAny(
                    started.Task :> Threading.Tasks.Task,
                    running :> Threading.Tasks.Task,
                    Threading.Tasks.Task.Delay(TimeSpan.FromSeconds 60.0)
                )
                |> Async.AwaitTask

            if not (obj.ReferenceEquals(first, started.Task)) then
                if running.IsFaulted then
                    raise running.Exception.InnerException

                failtest "the composed host did not start"

            use handler =
                new Net.Http.HttpClientHandler(AllowAutoRedirect = false, UseCookies = false)

            use client =
                new Net.Http.HttpClient(handler, BaseAddress = Uri $"http://127.0.0.1:{port}")

            do! body client
        finally
            if started.Task.IsCompletedSuccessfully then
                started.Task.Result.StopApplication()
                running.Wait(TimeSpan.FromSeconds 30.0) |> ignore

            Globalization.CultureInfo.DefaultThreadCurrentCulture <- culture
            Globalization.CultureInfo.DefaultThreadCurrentUICulture <- uiCulture
    }

/// One request: optional bearer token, optional browser navigation.
let coHostSend
    (client: Net.Http.HttpClient)
    (verb: Net.Http.HttpMethod)
    (path: string)
    (token: string option)
    (navigation: bool)
    =
    async {
        use request = new Net.Http.HttpRequestMessage(verb, path)

        token
        |> Option.iter (fun t -> request.Headers.Add("Authorization", "Bearer " + t))

        if navigation then
            request.Headers.Add("Accept", "text/html")

        if verb = Net.Http.HttpMethod.Post then
            request.Content <- new Net.Http.StringContent("[]", Text.Encoding.UTF8, "application/json")

        use! response = client.SendAsync request |> Async.AwaitTask
        let! text = response.Content.ReadAsStringAsync() |> Async.AwaitTask

        let location =
            match response.Headers.Location with
            | null -> None
            | l -> Some(string l)

        return int response.StatusCode, text, location
    }