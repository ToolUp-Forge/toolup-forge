module ToolUp.ContainerSchedulers.Tests.DockerLocalContainerSchedulerTests

open System
open System.Collections.Generic
open System.IO
open System.Threading
open Expecto
open ToolUp.Platform
open ToolUp.Platform.Infra
open ToolUp.Platform.Compose
open ToolUp.Platform.Tests.Contracts
open ToolUp.ContainerSchedulers.DockerLocal.Scheduler

// ─── IContainerScheduler binding (DockerLocal — env-gated) ───────────
//
// The Docker-backed leg runs only when the local Docker socket /
// named pipe is reachable. CI without Docker reports the pack
// `Pending` rather than failing — same convention as the
// AIProvider live-API packs.

let private dockerSocketReachable () =
    try
        let config = DockerLocalContainerSchedulerConfig.defaults

        if
            System.Runtime.InteropServices.RuntimeInformation.IsOSPlatform
                System.Runtime.InteropServices.OSPlatform.Windows
        then
            // On Windows, check the named pipe exists by attempting a
            // 250ms connect.
            use pipe =
                new System.IO.Pipes.NamedPipeClientStream(
                    ".",
                    config.WindowsPipeName,
                    System.IO.Pipes.PipeDirection.InOut,
                    System.IO.Pipes.PipeOptions.Asynchronous
                )

            try
                pipe.Connect(250)
                true
            with _ ->
                false
        else
            File.Exists config.UnixSocketPath
    with _ ->
        false

/// Remove a container from the local Docker engine. The scheduler's
/// `StopContainer` leaves an exited container behind, which is right for a
/// deployment and wrong for a test leg that launches one per case.
let private removeDockerContainer (containerId: string) : Async<unit> = async {
    let config = DockerLocalContainerSchedulerConfig.defaults
    let handler = new System.Net.Http.SocketsHttpHandler()

    handler.ConnectCallback <-
        Func<System.Net.Http.SocketsHttpConnectionContext, CancellationToken, Threading.Tasks.ValueTask<Stream>>
            (fun _ ct ->
                Threading.Tasks.ValueTask<Stream>(
                    task {
                        if OperatingSystem.IsWindows() then
                            let pipe =
                                new Pipes.NamedPipeClientStream(
                                    ".",
                                    config.WindowsPipeName,
                                    Pipes.PipeDirection.InOut,
                                    Pipes.PipeOptions.Asynchronous
                                )

                            do! pipe.ConnectAsync ct
                            return pipe :> Stream
                        else
                            let socket =
                                new Net.Sockets.Socket(
                                    Net.Sockets.AddressFamily.Unix,
                                    Net.Sockets.SocketType.Stream,
                                    Net.Sockets.ProtocolType.Unspecified
                                )

                            do!
                                socket
                                    .ConnectAsync(Net.Sockets.UnixDomainSocketEndPoint config.UnixSocketPath, ct)
                                    .AsTask()

                            return new Net.Sockets.NetworkStream(socket, ownsSocket = true) :> Stream
                    }
                ))

    use client = PlatformHttpClient.createWith EgressSurface.Other handler
    client.BaseAddress <- Uri(sprintf "http://localhost/%s/" config.ApiVersion)

    use! _ =
        client.DeleteAsync(sprintf "containers/%s?force=true" containerId)
        |> Async.AwaitTask

    ()
}

/// The Docker scheduler, with every container the contract stops then
/// removed: the `--rm` the leg needs so a run leaves nothing behind.
let private removingOnStop (inner: IContainerScheduler) : IContainerScheduler =
    { new IContainerScheduler with
        member _.LaunchContainer(tenantId, spec) = inner.LaunchContainer(tenantId, spec)

        member _.StopContainer containerId = async {
            let! stopped = inner.StopContainer containerId

            match stopped with
            | Ok() -> do! removeDockerContainer containerId
            | Error _ -> ()

            return stopped
        }

        member _.RestartContainer containerId = inner.RestartContainer containerId
        member _.GetContainerStatus containerId = inner.GetContainerStatus containerId
        member _.ListContainers tenantId = inner.ListContainers tenantId
        member _.StreamLogs(containerId, fromTime) = inner.StreamLogs(containerId, fromTime)
    }

let containerSchedulerDockerLocalTests =
    if dockerSocketReachable () then
        let binding: IContainerSchedulerContract.ContainerSchedulerBinding = {
            Factory =
                fun () ->
                    DockerLocalContainerScheduler.create DockerLocalContainerSchedulerConfig.defaults
                    |> removingOnStop
            BackendReal = true
            SampleImage = "alpine:latest"
            SampleTenantId = "tenant-docker-local"
        }

        IContainerSchedulerContract.tests "DockerLocalContainerScheduler" binding
    else
        testList "DockerLocalContainerScheduler — IContainerScheduler contract (skipped)" [
            testCase "Docker socket not reachable — pack skipped on this machine"
            <| fun _ -> skiptest "no Docker socket available; set up Docker Desktop / dockerd to exercise"
        ]

// ─── DockerLocal wire DTOs (always-on, no Docker needed) ─────────────
//
// Pins the serialisability of the Docker API DTOs through the same
// plain-STJ options shape the scheduler builds (PropertyNamingPolicy =
// null — Docker's API is PascalCase — plus case-insensitive reads).
// The DTOs were originally `private`, and System.Text.Json's
// reflection serialiser only sees public property getters and
// constructors: every create call posted `{}` and every inspect /
// list deserialise threw `NotSupportedException`. The defect stayed
// latent because the Docker-backed contract leg above is env-gated on
// a reachable Docker socket; this pack runs everywhere.

let dockerWireDtoTests =
    let jsonOptions =
        System.Text.Json.JsonSerializerOptions(PropertyNamingPolicy = null, PropertyNameCaseInsensitive = true)

    let serialize value =
        System.Text.Json.JsonSerializer.Serialize(value, jsonOptions)

    let deserialize (json: string) : 'T =
        System.Text.Json.JsonSerializer.Deserialize<'T>(json, jsonOptions)

    testList "DockerLocalContainerScheduler — wire DTOs" [
        testCase "DockerCreateRequest serialises its fields PascalCase (not `{}`)"
        <| fun _ ->
            let labels = Dictionary<string, string>()
            labels["tenantId"] <- "tenant-1"
            let exposed = Dictionary<string, obj>()
            exposed["8080/tcp"] <- box (obj ())

            let request: DockerCreateRequest = {
                Image = "alpine:latest"
                Env = [| "A=1" |]
                Labels = labels
                ExposedPorts = exposed
                Healthcheck = null
            }

            use doc = System.Text.Json.JsonDocument.Parse(serialize request)
            let root = doc.RootElement

            Expect.equal (root.GetProperty("Image").GetString()) "alpine:latest" "Image written PascalCase"
            let env0 = root.GetProperty("Env")[0]
            Expect.equal (env0.GetString()) "A=1" "Env written"

            Expect.equal (root.GetProperty("Labels").GetProperty("tenantId").GetString()) "tenant-1" "Labels written"

            let hasExposedPorts, exposedEl = root.TryGetProperty "ExposedPorts"
            Expect.isTrue hasExposedPorts "ExposedPorts written"

            Expect.equal
                (exposedEl.GetProperty("8080/tcp").ValueKind)
                System.Text.Json.JsonValueKind.Object
                "port key maps to an empty object, per the Docker create contract"

        testCase "DockerCreateResponse deserialises a containers/create body"
        <| fun _ ->
            let parsed: DockerCreateResponse = deserialize """{"Id":"abc123","Warnings":[]}"""

            Expect.equal parsed.Id "abc123" "Id read"

        testCase "DockerInspectResponse deserialises nested State + Config"
        <| fun _ ->
            let body =
                """{
  "Id": "abc123",
  "State": { "Status": "exited", "Running": false, "Restarting": false, "Dead": false, "ExitCode": 0,
             "StartedAt": "2024-01-01T00:00:00Z", "FinishedAt": "2024-01-01T00:01:00Z", "Error": "" },
  "Config": { "Image": "alpine:latest", "Labels": { "tenantId": "tenant-1" } }
}"""

            let parsed: DockerInspectResponse = deserialize body
            Expect.equal parsed.Id "abc123" "Id read"
            Expect.equal parsed.State.Status "exited" "State.Status read"
            Expect.equal parsed.Config.Image "alpine:latest" "Config.Image read"
            Expect.equal parsed.Config.Labels["tenantId"] "tenant-1" "Config.Labels read"

        testCase "DockerListItem array deserialises a containers/json body"
        <| fun _ ->
            let body =
                """[{"Id":"abc","Image":"alpine:latest","Labels":{"tenantId":"t1"},"State":"running","Status":"Up 2 minutes"}]"""

            let parsed: DockerListItem[] = deserialize body
            Expect.equal parsed.Length 1 "one item"
            Expect.equal parsed[0].Id "abc" "Id read"
            Expect.equal parsed[0].State "running" "State read"
            Expect.equal parsed[0].Labels["tenantId"] "t1" "Labels read"
    ]