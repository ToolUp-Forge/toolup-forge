// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.AI.Wire.Conformance.ConformanceSuite

// The ONE dual-run harness. This single source compiles under BOTH hosts:
//   • the Fable host opens the node:test facade (CONFORMANCE_NODE, set by
//     the Fable .fsproj — and FABLE_COMPILER, which Fable defines itself);
//   • the .NET host opens Expecto.
// Both facades expose the same testCase / testList / Expect.* shapes, so the
// assertion logic below is expressed once and provably cannot drift between
// the .NET and Fable backends — the GP-12 portability contract for the AI
// connector wire layer.
#if FABLE_COMPILER || CONFORMANCE_NODE
open ToolUp.AI.Wire.Conformance.NodeTest
#else
open Expecto
#endif

open ToolUp.Platform.AI
open ToolUp.AI.Wire
open ToolUp.AI.Wire.Tests
open ToolUp.Remoting.Json

let suite =
    testList "ToolUp.AI.Wire conformance (dual-host: .NET ↔ Fable)" [

        // ── 1. Request byte-parity — the uniform cross-provider corpus ──
        //
        // Every provider's request build must emit byte-identical JSON to
        // its hand-authored golden. Run on both hosts, a green pass proves
        // the bytes are identical across the .NET and Fable backends.
        testList "request byte-parity (all providers)" [
            for name, actual, golden in Corpus.requestFixtures do
                testCase name (fun () -> Expect.equal actual golden "request body bytes")
        ]

        // ── 1b. Block parts — the node never leaves as a payload ──
        //
        // A block's text stand-ins render identically on both hosts, and no
        // provider request body built from a history holding blocks carries
        // the node (its marker is absent; its summary is present).
        testList "block parts" [
            testCase "the audit summary names the table, metric and fact count, never the node" (fun () ->
                Expect.equal
                    (AIContentPart.redactedSummary BlockPartFixtures.tableBlock)
                    BlockPartFixtures.tableSummary
                    "table block summary"

                Expect.equal
                    (AIContentPart.redactedSummary BlockPartFixtures.trendBlock)
                    BlockPartFixtures.trendSummary
                    "trend block summary")

            testCase "a table block exports as a markdown table of its provenance" (fun () ->
                Expect.equal
                    (AIContentPart.exportPlaceholder 2 BlockPartFixtures.tableBlock)
                    BlockPartFixtures.tableExport
                    "table export")

            testCase "a table block drawn through a view exports the view points it cites" (fun () ->
                Expect.equal
                    (AIContentPart.redactedSummary BlockPartFixtures.viewBlock)
                    BlockPartFixtures.viewSummary
                    "view block summary"

                Expect.equal
                    (AIContentPart.exportPlaceholder 1 BlockPartFixtures.viewBlock)
                    BlockPartFixtures.viewExport
                    "view block export")

            testCase "any other block exports as a placeholder naming its request" (fun () ->
                Expect.equal
                    (AIContentPart.exportPlaceholder 3 BlockPartFixtures.trendBlock)
                    BlockPartFixtures.trendExport
                    "trend export")

            testCase "a multipart message's text fallback carries the summaries, not the nodes" (fun () ->
                let assistant = List.last BlockPartFixtures.providerHistory

                Expect.equal
                    assistant.Content
                    (String.concat " " [
                        BlockPartFixtures.Prose
                        BlockPartFixtures.tableSummary
                        BlockPartFixtures.trendSummary
                    ])
                    "Content"

                Expect.isTrue (not (AIProviderMessage.isMultimodal assistant)) "a block is not an image")

            for name, body, _ in Corpus.blockRequestFixtures do
                testCase (name + " carries the summaries and no node payload") (fun () ->
                    Expect.isTrue (not (body.Contains BlockPartFixtures.NodeMarker)) "the node marker is absent"
                    Expect.isTrue (body.Contains "[block: table, table=daily-trade") "the table summary is present"
                    Expect.isTrue (body.Contains "[block: trend, table=daily-trade") "the trend summary is present")
        ]

        // ── 1c. Numbers at the precision boundary ──
        //
        // A number keeps the digits it was written with: every text below
        // survives parse-then-serialize byte for byte on both hosts, and a
        // number a double holds exactly is written as it always was.
        testList "numbers at the precision boundary" [
            for name, value, golden in NumberFixtures.builtPairs do
                testCase ("built: " + name) (fun () -> Expect.equal (JsonHost.serialize value) golden "wire bytes")

            for name, text in NumberFixtures.roundTrips do
                testCase ("round trip: " + name) (fun () ->
                    Expect.equal
                        (JsonHost.parse text |> Option.map JsonHost.serialize)
                        (Some text)
                        "re-serialized text")

            testCase "an int64 past 2^53 reads exactly" (fun () ->
                Expect.equal
                    (JsonHost.parse "9007199254740993" |> Option.bind JsonValue.asInt64)
                    (Some 9007199254740993L)
                    "asInt64")

            testCase "a count written with a fraction reads by value" (fun () ->
                Expect.equal (JsonHost.parse "7.0" |> Option.bind JsonValue.asInt) (Some 7) "asInt")

            for name, text, int32, int64, decimal' in NumberFixtures.exactReads do
                testCase ("exact read: " + name) (fun () ->
                    let value = JsonHost.parse text
                    Expect.equal (value |> Option.bind JsonValue.asInt) int32 "asInt"
                    Expect.equal (value |> Option.bind JsonValue.asInt64) int64 "asInt64"
                    // Compared by value: a decimal's scale is not its value.
                    Expect.isTrue ((value |> Option.bind JsonValue.asDecimal) = decimal') "asDecimal")

            for name, text in NumberFixtures.notWhole do
                testCase ("not a whole number: " + name) (fun () ->
                    let value = JsonHost.parse text
                    Expect.equal (value |> Option.bind JsonValue.asInt) None "asInt"
                    Expect.equal (value |> Option.bind JsonValue.asInt64) None "asInt64")

            for name, text, printed in NumberFixtures.printedDecimals do
                testCase ("printed decimal: " + name) (fun () ->
                    let read (text: string) =
                        JsonHost.parse text |> Option.bind JsonValue.asDecimal

                    let first = read text
                    Expect.equal (first |> Option.map string) (Some printed) "as read"

                    let written = first |> Option.map (jdecimal >> JsonHost.serialize)
                    Expect.equal written (Some printed) "as written back"
                    Expect.equal (written |> Option.bind read |> Option.map string) (Some printed) "as read again")

            for name, text, rounded, floored, ceiled in NumberFixtures.roundedDecimals do
                testCase ("rounded decimal: " + name) (fun () ->
                    let read = JsonHost.parse text |> Option.bind JsonValue.asDecimal
                    let rounds = read |> Option.map (fun d -> System.Math.Round(d, 2))
                    Expect.isTrue (rounds = Some rounded) "to two places"
                    Expect.isTrue ((read |> Option.map floor) = Some floored) "floor"
                    Expect.isTrue ((read |> Option.map ceil) = Some ceiled) "ceiling")

            testCase "a digit after a long run of zeros is read in linear time" (fun () ->
                let value = JsonHost.parse NumberFixtures.longRun
                let started = System.DateTime.UtcNow
                Expect.equal (value |> Option.bind JsonValue.asInt64) None "asInt64"
                Expect.isTrue ((value |> Option.bind JsonValue.asDecimal) = None) "asDecimal"
                let seconds = (System.DateTime.UtcNow - started).TotalSeconds
                Expect.isTrue (seconds < 5.0) "read within five seconds")

            testCase "a float below a double's smallest reads as zero" (fun () ->
                Expect.equal (JsonHost.parse "1e-400" |> Option.bind JsonValue.asFloat) (Some 0.0) "asFloat")
        ]

        // ── 1d. The one writer's string escaping, run-copied ──
        testList "string escaping" [
            for name, text, literal in StringFixtures.cases do
                testCase name (fun () ->
                    Expect.equal (JsonHost.serialize (jstr text)) literal "string literal"

                    Expect.equal
                        (JsonHost.escape text)
                        (literal.Substring(1, literal.Length - 2))
                        "escape is the literal without its quotes")
        ]

        // ── 2. Response structural-parity — OpenAI ──
        testList "response parity — openai" [
            for name, parsed, expected in Corpus.openAIResponseFixtures do
                testCase name (fun () -> Expect.equal parsed expected "parsed AIProviderResponse")
        ]

        // ── 3. Response structural-parity — Gemini ──
        testList "response parity — gemini" [
            for name, parsed, expected in Corpus.geminiResponseFixtures do
                testCase name (fun () -> Expect.equal parsed expected "parsed AIProviderResponse")
        ]

        // ── 4. Response structural-parity — Claude (non-streaming) ──
        //
        // Claude's parse returns the response directly (no Result). Assert
        // the documented fields decomposed, mirroring the proven smoke:
        // content + tool call (id/name/re-serialized input) + split usage.
        testCase "response parity — claude/text+tool_use+usage" (fun () ->
            let r = ClaudeWireFixtures.parsedResponse ()
            Expect.equal r.Content "Hello" "content"
            Expect.equal r.StopReason StopReason.ToolUse "stop reason"

            match r.ToolCalls with
            | [ tc ] ->
                Expect.equal tc.Id "toolu_1" "tool call id"
                Expect.equal tc.Name "get_time" "tool call name"
                Expect.equal tc.Arguments """{"tz":"UTC"}""" "tool input re-serialized"
            | _ -> Expect.isTrue false "expected exactly one tool call"

            match r.Usage with
            | Some u ->
                Expect.equal u.PromptTokens 15 "prompt tokens"
                Expect.equal u.CachedPromptTokens 2 "cached tokens"
                Expect.equal u.OutputTokens 5 "output tokens"
            | None -> Expect.isTrue false "usage should be populated")

        // ── 5. Streaming assembly parity — Claude SSE state machine ──
        //
        // The pure `ClaudeStreaming` machine folds a canned `data:` chunk
        // sequence identically on both hosts: text accumulation, out-of-band
        // tool-argument assembly, split usage, and the post-stream `{}`
        // default-fill for a zero-input tool call.
        testList "streaming parity — claude" [
            testCase "text + tool-call assembly + split usage" (fun () ->
                let response, emitted =
                    ClaudeWireFixtures.foldStream ClaudeWireFixtures.streamingChunks

                Expect.equal emitted "Hello world" "onStream surfaced the text deltas"
                Expect.equal response.Content "Hello world" "Content accumulated"
                Expect.equal response.StopReason StopReason.ToolUse "stop reason"

                match response.ToolCalls with
                | [ tc ] ->
                    Expect.equal tc.Id "toolu_9" "tool call id"
                    Expect.equal tc.Name "lookup" "tool call name"
                    Expect.equal tc.Arguments ClaudeWireFixtures.streamingExpectedArguments "assembled Arguments"
                | _ -> Expect.isTrue false "expected exactly one tool call"

                match response.Usage with
                | Some u ->
                    Expect.equal u.PromptTokens 22 "prompt tokens (12 + 4 + 6)"
                    Expect.equal u.OutputTokens 7 "cumulative output tokens"
                | None -> Expect.isTrue false "usage should be populated")

            testCase "zero-input tool call defaults Arguments to {}" (fun () ->
                let response, emitted =
                    ClaudeWireFixtures.foldStream ClaudeWireFixtures.streamingZeroArgChunks

                Expect.equal emitted "" "no text deltas emitted"

                match response.ToolCalls with
                | [ tc ] -> Expect.equal tc.Arguments "{}" "empty Arguments default-filled"
                | _ -> Expect.isTrue false "expected exactly one tool call"

                Expect.isNone response.Usage "no usage event ⇒ Usage None")
        ]
    ]