// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.Platform.Tests.AI.AIStreamFramingPinTests

open System
open System.Collections.Generic
open System.IO
open System.Text
open System.Text.Json
open System.Threading
open Expecto
open ToolUp.Platform
open ToolUp.Platform.AI
open ToolUp.AI
open ToolUp.Remoting
open ToolUp.Remoting.Server
open ToolUp.Remoting.Json.SystemTextJson
open ToolUp.Platform.Jobs

// ─── The legacy AI channel is byte-pinned across the migration ──
//
// Makes the chat turn ONE implementation with two sinks: the
// typed `AIStreamingApi.StreamChatV2` (per-call SSE, `event: chunk`
// frames) and the legacy `SubmitMessage` + `/api/ai/events` pair (the
// per-user push channel a consumer's AI side panel reads with
// `EventSource.onmessage`). The acceptance is that the legacy channel
// carries EXACTLY the bytes it carried before — a consumer that never
// adopts the typed endpoint must see no change.
//
// These tests pin that claim at the wire, in three parts:
//
//   1. the legacy frames for a representative turn are a LITERAL golden
//      string, recorded from the code before the handler was made one
//      implementation (a refactor that changes one byte of the legacy framing
//      fails here);
//   2. the typed channel's `data:` payloads for the same events are the
//      legacy `data:` payloads byte-for-byte — both sides serialise with
//      `FableConverters`, so a client can move to the typed endpoint and
//      parse each chunk with the parser it already has;
//   3. one producer driven through the `AsyncStream.fromCallback` bridge
//      (the typed shape) and through the legacy sink (`SSEHandler.sendEvent`)
//      delivers the same event sequence to both — which is the
//      structural fact the one implementation relies on when `SubmitMessage` and
//      `StreamChatV2` share the turn and differ only in the sink.

/// Records every frame the manager writes to one connection.
type private CapturingSink() =
    let buffer = new MemoryStream()
    member _.Text = Encoding.UTF8.GetString(buffer.ToArray())

    interface IConnectionSink with
        member _.DisconnectToken = CancellationToken.None

        member _.WriteFrame(bytes, _) = async {
            buffer.Write(bytes, 0, bytes.Length)
            return ()
        }

let private conversationId = Guid "0a3d3e4c-1a2b-4c5d-8e9f-000000000001"
let private taskId = Guid "0a3d3e4c-1a2b-4c5d-8e9f-000000000002"
let private toolCallId = Guid "0a3d3e4c-1a2b-4c5d-8e9f-000000000003"
let private messageId = Guid "0a3d3e4c-1a2b-4c5d-8e9f-000000000004"

/// A representative chat turn: status flip, deltas (one carrying a
/// literal newline and a quote — the two characters SSE framing and JSON
/// escaping both care about), a tool round-trip, completion, terminal.
let private turn: AIStreamEvent list = [
    TaskStatusChanged(taskId, InProgress)
    MessageDelta(conversationId, "Hel")
    MessageDelta(conversationId, "lo\n\"world\"")
    ToolCallStarted(conversationId, "search", toolCallId)
    ToolCallCompleted(conversationId, toolCallId, "{\"n\":1}")
    MessageComplete(conversationId, messageId)
    TaskStatusChanged(taskId, AITaskCompleted)
]

/// A refused turn — the ownership-refusal path emits a single terminal.
let private refusedTurn: AIStreamEvent list = [
    TaskStatusChanged(taskId, AITaskFailed "Conversation does not belong to the current user — refusing to append.")
]

/// The typed stream's terminal predicate (mirrors
/// `AIAssistantHandler.isTerminalStreamEvent`).
let private isTerminal =
    function
    | TaskStatusChanged(_, AITaskCompleted)
    | TaskStatusChanged(_, AITaskFailed _) -> true
    | _ -> false

/// Drive `events` through the legacy sink exactly as the handler does —
/// `SSEHandler.sendEvent` over a real `SSEConnectionManager` with one
/// registered connection — and return the bytes that connection saw.
let private legacyWire (scopeId: string) (events: AIStreamEvent list) : string =
    use manager = new SSEConnectionManager()
    let sink = CapturingSink()

    match manager.Add(scopeId, sink) with
    | Ok() -> ()
    | Error _ -> failtest "capture connection refused"

    for e in events do
        SSEHandler.sendEvent manager scopeId e

    // Delivery is per-connection and asynchronous now, so
    // "I broadcast, therefore the sink has the bytes" stopped being
    // true. The manager's own drain point is the sync barrier; the
    // pinned bytes below are unchanged, only the moment we read them.
    if not (manager.WaitForDelivery()) then
        failtest "the capture connection did not drain within the delivery budget"

    sink.Text

/// Enumerate an `IAsyncEnumerable` to a list (the dispatcher's loop, minus
/// the framing).
let private collect (source: IAsyncEnumerable<'T>) : 'T list =
    task {
        let enumerator = source.GetAsyncEnumerator CancellationToken.None
        let acc = ResizeArray<'T>()
        let mutable go = true

        while go do
            let! moved = enumerator.MoveNextAsync()

            if moved then acc.Add enumerator.Current else go <- false

        do! enumerator.DisposeAsync()
        return List.ofSeq acc
    }
    |> fun t -> t.Result

let private fableJson = PlatformJson.options

/// The typed channel's payload for one event: what the dispatcher writes
/// inside the `event: chunk` frame (`JsonSerializer.Serialize` with the
/// `Remoting.createApi ()` default options — the same `FableConverters`).
let private typedPayload (e: AIStreamEvent) : string = JsonSerializer.Serialize(e, fableJson)

// ─── The golden bytes ───────────────────────────────────────────────────
//
// Recorded from `SSEHandler.sendEvent` at forge ff8e323c (2026-09-15),
// BEFORE `AIAssistantHandler` was made one implementation. Do not regenerate this
// from the code under test: the value IS the contract the legacy client
// reads, and a change here is a wire break for every `/api/ai/events`
// consumer.

let private legacyGolden =
    "data: {\"TaskStatusChanged\":[\"0a3d3e4c-1a2b-4c5d-8e9f-000000000002\",\"InProgress\"]}\n\n"
    + "data: {\"MessageDelta\":[\"0a3d3e4c-1a2b-4c5d-8e9f-000000000001\",\"Hel\"]}\n\n"
    + "data: {\"MessageDelta\":[\"0a3d3e4c-1a2b-4c5d-8e9f-000000000001\",\"lo\\n\\\"world\\\"\"]}\n\n"
    + "data: {\"ToolCallStarted\":[\"0a3d3e4c-1a2b-4c5d-8e9f-000000000001\",\"search\",\"0a3d3e4c-1a2b-4c5d-8e9f-000000000003\"]}\n\n"
    + "data: {\"ToolCallCompleted\":[\"0a3d3e4c-1a2b-4c5d-8e9f-000000000001\",\"0a3d3e4c-1a2b-4c5d-8e9f-000000000003\",\"{\\\"n\\\":1}\"]}\n\n"
    + "data: {\"MessageComplete\":[\"0a3d3e4c-1a2b-4c5d-8e9f-000000000001\",\"0a3d3e4c-1a2b-4c5d-8e9f-000000000004\"]}\n\n"
    + "data: {\"TaskStatusChanged\":[\"0a3d3e4c-1a2b-4c5d-8e9f-000000000002\",\"AITaskCompleted\"]}\n\n"

// ─── The block event ───────────────────────────────────────
//
// A part a server-resident tool attached reaches the stream as one more
// default `message` frame, framed exactly as every other event. The part is
// the conversation record's own encoding of an `AIContentPart` (the same
// `FableConverters` writer), so a client parses it with the decoder that
// already reads a persisted block. Recorded from
// `SSEHandler.sendEvent` when the event was added; like the goldens above,
// a change here is a wire break.

let private blockPart =
    BlockPart(
        """{"kind":"table","rows":[["north",120]]}""",
        {
            Kind = "table"
            Request = """{"kind":"table","tableId":"daily-trade"}"""
            FactIds = [ "fact-0001" ]
            Withheld = [
                {
                    PolicyRef = "trade-figures"
                    Count = 2
                }
            ]
            TableId = "daily-trade"
            Metric = "revenue"
            Period = "2026-10-26"
            ViewCitations = Some []
        }
    )

/// A tool round that attached a block: the call, its result, the block,
/// then the final message.
let private blockTurn: AIStreamEvent list = [
    ToolCallStarted(conversationId, "render_table", toolCallId)
    ToolCallCompleted(conversationId, toolCallId, "{\"n\":1}")
    BlockAttached(conversationId, blockPart)
    MessageComplete(conversationId, messageId)
]

let private blockGolden =
    "data: {\"ToolCallStarted\":[\"0a3d3e4c-1a2b-4c5d-8e9f-000000000001\",\"render_table\",\"0a3d3e4c-1a2b-4c5d-8e9f-000000000003\"]}\n\n"
    + "data: {\"ToolCallCompleted\":[\"0a3d3e4c-1a2b-4c5d-8e9f-000000000001\",\"0a3d3e4c-1a2b-4c5d-8e9f-000000000003\",\"{\\\"n\\\":1}\"]}\n\n"
    + "data: {\"BlockAttached\":[\"0a3d3e4c-1a2b-4c5d-8e9f-000000000001\",{\"BlockPart\":[\"{\\\"kind\\\":\\\"table\\\",\\\"rows\\\":[[\\\"north\\\",120]]}\",{\"Kind\":\"table\",\"Request\":\"{\\\"kind\\\":\\\"table\\\",\\\"tableId\\\":\\\"daily-trade\\\"}\",\"FactIds\":[\"fact-0001\"],\"Withheld\":[{\"PolicyRef\":\"trade-figures\",\"Count\":2}],\"TableId\":\"daily-trade\",\"Metric\":\"revenue\",\"Period\":\"2026-10-26\",\"ViewCitations\":[]}]}]}\n\n"
    + "data: {\"MessageComplete\":[\"0a3d3e4c-1a2b-4c5d-8e9f-000000000001\",\"0a3d3e4c-1a2b-4c5d-8e9f-000000000004\"]}\n\n"

let private refusedGolden =
    "data: {\"TaskStatusChanged\":[\"0a3d3e4c-1a2b-4c5d-8e9f-000000000002\",{\"AITaskFailed\":\"Conversation does not belong to the current user — refusing to append.\"}]}\n\n"

/// The typed channel's frame for one serialised event: an id-less chunk.
let private typedChunk (json: string) : string =
    Sse.encode (StreamFrame.Chunk(None, json))

/// A frame's data, whatever its event.
let private payloadOf (frame: StreamFrame) : string =
    match frame with
    | StreamFrame.Chunk(_, json)
    | StreamFrame.Error json -> json
    | StreamFrame.Other(_, _, data) -> data
    | StreamFrame.Complete -> "{}"

/// A default `message` event with no `id:` line: the legacy channel's shape.
let private isDefaultMessage (frame: StreamFrame) : bool =
    match frame with
    | StreamFrame.Other("message", None, _) -> true
    | _ -> false

[<Tests>]
let tests =
    testList "Phase 69c.F — legacy AI SSE channel byte pin" [

        test "the legacy /api/ai/events frames for a chat turn are the recorded bytes" {
            let actual = legacyWire "user-1" turn

            if actual <> legacyGolden then
                // Render both so a diff is readable in the failure, then fail.
                failtestf "legacy AI SSE framing changed.\n--- expected ---\n%s\n--- actual ---\n%s" legacyGolden actual
        }

        test "the legacy refusal terminal is the recorded bytes" {
            Expect.equal (legacyWire "user-1" refusedTurn) refusedGolden "ownership-refusal terminal frame"
        }

        test "Phase 1131: the block event is framed as the recorded bytes, on both channels" {
            let actual = legacyWire "user-1" blockTurn

            if actual <> blockGolden then
                failtestf "block event framing changed.\n--- expected ---\n%s\n--- actual ---\n%s" blockGolden actual

            let frames = Sse.parse actual

            Expect.all frames isDefaultMessage "the block event is a default message frame, like every legacy event"

            let typedPayloads =
                blockTurn
                |> List.map (typedPayload >> typedChunk)
                |> String.concat ""
                |> Sse.parse
                |> List.map payloadOf

            Expect.equal typedPayloads (frames |> List.map payloadOf) "the typed channel carries the same payload bytes"

            let blockFrame = payloadOf (List.item 2 frames)

            Expect.stringContains
                blockFrame
                (JsonSerializer.Serialize(blockPart, fableJson))
                "the part is the conversation record's own encoding of the part"
        }

        test "the notification channel's frames are Core's grammar, bytes unchanged" {
            Expect.equal
                (Encoding.UTF8.GetString(SSE.dataFrame "{\"a\":1}"))
                "data: {\"a\":1}\n\n"
                "a default message event carries no event: line"

            Expect.equal
                (Encoding.UTF8.GetString(SSE.namedFrame "kind" "{\"a\":1}"))
                "event: kind\ndata: {\"a\":1}\n\n"
                "a named event"

            Expect.equal
                (Encoding.UTF8.GetString(SSE.dataFrame "{\n\"a\":1}"))
                "data: {\ndata: \"a\":1}\n\n"
                "a payload carrying a line feed is framed one data: line per line, never cut short"
        }

        test "an event's trace kind is the case name its frame carries" {
            let verdict: AnswerVerification = {
                Verified = 0
                Unmatched = 0
                Unverifiable = 0
                Numbers = []
                Mode = "Annotate"
            }

            let everyCase = [
                yield! turn
                StreamError "boom"
                StreamCancelled conversationId
                ClientToolInvoke(taskId, toolCallId, "t", "{}", None, None)
                AnswerVerified(conversationId, verdict)
                AIConsentRequired(taskId, toolCallId, conversationId, "t", "m", "", "")
                ToolApprovalRequired(taskId, toolCallId, conversationId, "t", "m", "s", "d", "")
                BlockAttached(conversationId, ToolUp.Platform.AI.TextPart "x")
            ]

            for e in everyCase do
                let payload = JsonSerializer.Serialize(e, fableJson)
                Expect.stringStarts payload $"{{\"{AIStreamEvent.kind e}\":" "the kind names the frame's case"
        }

        test "legacy frames are default `message` events — the client reads them with onmessage" {
            let frames = Sse.parse (legacyWire "user-1" turn)
            Expect.equal frames.Length turn.Length "one frame per event"

            Expect.all frames isDefaultMessage "no event: and no id: line on the legacy channel"
        }

        test "the typed channel's chunk payloads are the legacy data payloads byte-for-byte" {
            let legacyPayloads = Sse.parse (legacyWire "user-1" turn) |> List.map payloadOf

            let typedPayloads =
                turn
                |> List.map (typedPayload >> typedChunk)
                |> String.concat ""
                |> Sse.parse
                |> List.map payloadOf

            Expect.equal typedPayloads legacyPayloads "same serializer on both channels ⇒ same payload bytes per event"
        }

        test "one producer, two sinks: the typed bridge and the legacy sink see the same turn" {
            // The typed shape: the producer emits through the bridge's sink.
            let typed =
                AsyncStream.fromCallback isTerminal (fun emit -> async {
                    for e in turn do
                        emit e
                })
                |> collect

            Expect.equal typed turn "the typed stream yields every event, ending on the terminal"

            // The legacy shape: the SAME producer emits through the legacy sink.
            use manager = new SSEConnectionManager()
            let sink = CapturingSink()
            manager.Add("user-1", sink) |> ignore
            let legacySink = SSEHandler.sendEvent manager "user-1"

            for e in turn do
                legacySink e

            if not (manager.WaitForDelivery()) then
                failtest "the capture connection did not drain within the delivery budget"

            Expect.equal sink.Text legacyGolden "the legacy sink over the same producer writes the pinned bytes"
        }

        // ─── The deprecation window, on the wire ──
        //
        // The legacy channel stays mounted and byte-identical; what it
        // gains is a header saying so. Both halves are pinned here
        // because both are promises: the announcement must be present
        // and machine-readable, and the REMOVAL date must be absent
        // until the SDK can honestly make one.

        test "the legacy channel announces its deprecation in a machine-readable header" {
            let ctx = Microsoft.AspNetCore.Http.DefaultHttpContext()
            SSEHandler.writeDeprecationHeaders ctx.Response

            Expect.equal
                (string ctx.Response.Headers["Deprecation"])
                SSEHandler.LegacyChannelDeprecatedOn
                "the Deprecation header carries the date the window opened, in IMF-fixdate form"

            let link = string ctx.Response.Headers["Link"]

            Expect.isTrue
                (link.Contains "rel=\"deprecation\"")
                "the Link header is typed as the deprecation relation, not a bare URL"

            Expect.isTrue
                (link.Contains "docs/migrations/69c-streaming-asyncseq-adoption.md")
                "and points at the migration guide a consumer has to act on"
        }

        test "no Sunset header is emitted — a removal date is a promise the SDK cannot yet make" {
            let ctx = Microsoft.AspNetCore.Http.DefaultHttpContext()
            SSEHandler.writeDeprecationHeaders ctx.Response

            Expect.isFalse
                (ctx.Response.Headers.ContainsKey "Sunset")
                "removal waits on a major boundary AND a pinned consumer having migrated; until both hold, saying a date would be a promise the deprecation policy might not honour"
        }
    ]