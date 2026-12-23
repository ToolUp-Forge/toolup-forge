// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.AuditSinks.Tests.CrossModuleReadSinkTests

open System
open System.Collections.Concurrent
open System.IO
open System.IO.Compression
open System.Net
open System.Net.Http
open System.Text
open System.Threading
open System.Threading.Tasks
open Expecto
open Microsoft.Extensions.DependencyInjection
open Microsoft.AspNetCore.Http
open Microsoft.FSharp.Reflection
open ToolUp.Platform
open ToolUp.AI.AIAuditEvents
open ToolUp.Platform.BlobStorage
open ToolUp.Platform.Secrets
open ToolUp.Platform.Tests.Contracts
open ToolUp.AI
open DataManagementTypes
open ToolUp.Platform.Infra
open ToolUp.Platform.Audit
open ToolUp.Platform.Compose

// A cross-module read is a typed audit row, so every shipped sink carries it
// with no sink-code change. Each case goes through the sink's own projection.

let private syntheticRow (target: string option) (tool: string) (latencyMs: float) (outcome: string) = {
    ConversationId = Some(Guid.Parse "11111111-1111-1111-1111-111111111111")
    UserId = UserId "alice"
    SourceConvActiveModule = Some "Dashboard"
    TargetModule = target
    TargetModules = Option.toList target
    ToolName = tool
    ComponentId = ComponentId.value (ComponentId.forTool tool)
    QueryKey = None
    LatencyMs = latencyMs
    ResultBytes = 100
    Allowed = outcome = AICrossModuleAudit.OkOutcome
    Outcome = outcome
}

/// Always-200, body-recording transport. The shape both vendor sink test
/// packs already use; duplicated rather than shared because those are
/// `private` to their own modules.
type private RecordingHandler() =
    inherit HttpMessageHandler()

    let bodies = ConcurrentQueue<string>()

    member _.RecordedBodies: string list = bodies |> List.ofSeq

    override _.SendAsync(request: HttpRequestMessage, _ct: CancellationToken) : Task<HttpResponseMessage> = task {
        let! body =
            if isNull request.Content then
                Task.FromResult ""
            else
                request.Content.ReadAsStringAsync()

        bodies.Enqueue body
        return new HttpResponseMessage(HttpStatusCode.OK)
    }

type private FakeSecretStore() =
    interface ISecretStore with
        member _.GetSecret(_scope, _key) = async { return Some "test-token" }
        member _.SetSecret(_scope, _key, _value) = async { return Ok() }
        member _.DeleteSecret(_scope, _key) = async { return Ok() }
        member _.ListKeys _ = async { return [] }

let private gunzip (bytes: byte[]) : string =
    use input = new MemoryStream(bytes)
    use gz = new GZipStream(input, CompressionMode.Decompress)
    use reader = new StreamReader(gz, Encoding.UTF8)
    reader.ReadToEnd()

/// One envelope carrying a `CrossModuleRead`, for the sink assertions.
let private sinkEnvelope: AuditEnvelope =
    AuditEnvelope.create
        AuditSubject.unattributed
        "team-sinks"
        (DateTime(2026, 5, 28, 12, 0, 0, DateTimeKind.Utc))
        (AIAuditEvent.event (
            CrossModuleRead(syntheticRow (Some "Payroll") "_platform.ai.list_results" 12.0 AICrossModuleAudit.OkOutcome)
        ))

let tests =
    testList "Phase 36.E — cross-module audit + observability" [
        testList "Phase 9g replication — the new type reaches sinks with no sink-code change" [
            testCase "S3Archive writes it into the archive with no sink change"
            <| fun _ ->
                let storage = InMemoryBlobStorage.InMemoryBlobStorage() :> IBlobStorage

                let settings: ToolUp.Platform.AuditSinks.S3Archive.S3ArchiveSettings = {
                    Container = "audit-archive"
                    PathPrefix = None
                }

                let sink = ToolUp.Platform.AuditSinks.S3Archive.create "test-s3" settings storage

                match sink.Deliver [ sinkEnvelope ] |> Async.RunSynchronously with
                | Error msg -> failtestf "S3Archive refused the batch: %s" msg
                | Ok() ->
                    let blobs = storage.List("audit-archive", "") |> Async.RunSynchronously

                    match blobs with
                    | [ name ] ->
                        match storage.Download("audit-archive", name) |> Async.RunSynchronously with
                        | Error msg -> failtestf "archive blob unreadable: %s" msg
                        | Ok bytes ->
                            Expect.stringContains
                                (gunzip bytes)
                                AICrossModuleObservability.EventType
                                "the archived line carries the new discriminator"
                    | other -> failtestf "expected one archive blob, got %d" (List.length other)

            testCase "SplunkHec POSTs it with no sink change"
            <| fun _ ->
                let handler = new RecordingHandler()
                use httpClient = new HttpClient(handler)

                let settings: ToolUp.Platform.AuditSinks.SplunkHec.SplunkHecSettings = {
                    EndpointUrl = "https://localhost.invalid/services/collector/event"
                    Sourcetype = "toolup_audit"
                    Index = None
                    Host = None
                }

                let sink =
                    ToolUp.Platform.AuditSinks.SplunkHec.create
                        "test-splunk"
                        settings
                        (FakeSecretStore() :> ISecretStore)
                        "splunk_token"
                        httpClient

                match sink.Deliver [ sinkEnvelope ] |> Async.RunSynchronously with
                | Error msg -> failtestf "SplunkHec refused the batch: %s" msg
                | Ok() ->
                    let body = handler.RecordedBodies |> String.concat "\n"

                    Expect.stringContains
                        body
                        AICrossModuleObservability.EventType
                        "the HEC payload carries the new discriminator"

            testCase "DatadogLogs POSTs it with no sink change"
            <| fun _ ->
                let handler = new RecordingHandler()
                use httpClient = new HttpClient(handler)

                let settings: ToolUp.Platform.AuditSinks.DatadogLogs.DatadogLogsSettings = {
                    EndpointUrl = "https://localhost.invalid/api/v2/logs"
                    Service = "toolup"
                    Env = "test"
                    DdSource = "toolup_audit"
                    Host = None
                }

                let sink =
                    ToolUp.Platform.AuditSinks.DatadogLogs.create
                        "test-datadog"
                        settings
                        (FakeSecretStore() :> ISecretStore)
                        "datadog_key"
                        httpClient

                match sink.Deliver [ sinkEnvelope ] |> Async.RunSynchronously with
                | Error msg -> failtestf "DatadogLogs refused the batch: %s" msg
                | Ok() ->
                    let body = handler.RecordedBodies |> String.concat "\n"

                    Expect.stringContains
                        body
                        AICrossModuleObservability.EventType
                        "the Logs payload carries the new discriminator"

            testCase "the Phase 658 chained ledger records it with no sink change"
            <| fun _ ->
                let record = ToolUp.Platform.AuditSinks.ChainedLedger.recordOfEnvelope sinkEnvelope

                Expect.equal record.EventType AICrossModuleObservability.EventType "the ledger record's discriminator"

                Expect.isFalse (String.IsNullOrWhiteSpace record.Payload) "with a canonicalised payload to chain"

            testCase "the CEF formatter renders it rather than dropping it"
            <| fun _ ->
                let line =
                    ToolUp.Platform.AuditSinks.CefFormat.renderLine
                        ToolUp.Platform.AuditSinks.CefFormat.CefDeviceIdentity.defaults
                        sinkEnvelope

                Expect.stringContains line AICrossModuleObservability.EventType "the CEF `cat` field"

                Expect.isLessThanOrEqual
                    (Encoding.UTF8.GetByteCount line)
                    ToolUp.Platform.AuditSinks.CefFormat.MaxCefLineBytes
                    "within the CEF byte budget"
        ]
    ]