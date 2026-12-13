// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.AIProviders.Tests.Tests.ClaudeProviderTests

open Expecto
open ToolUp.Platform.AI
open ToolUp.AI
open ToolUp.AIProviders.Tests.Support
open ToolUp.AIProviders.Tests.Support.ProviderTestPack

// Per-provider binding for the Claude companion. Lives in its own file
// (rather than parameterising via `testList` inside a shared file) so
// each provider's run shows up as its own labelled testList in the
// Expecto report and per-provider issues are easy to bisect.

let private spec: ProviderSpec = {
    DisplayName = "Claude (Anthropic)"
    EnvVarName = "ANTHROPIC_API_KEY"
    Descriptor = {
        Id = ClaudeAIProvider.ProviderId
        DisplayName = "Claude"
        SupportedModels = ClaudeAIProvider.KnownModels
        DefaultModel = ClaudeAIProvider.DefaultModel
        Capabilities = {
            Streaming = true
            ToolUse = true
            Vision = true
            SupportsPromptCaching = true
            SupportsTriage = true
            TriageModelId = Some ClaudeAIProvider.DefaultModel
            ProviderName = ClaudeAIProvider.ProviderId
            Model = ClaudeAIProvider.DefaultModel
        }
    }
    CreateWithApiKey = ClaudeAIProvider.createWithApiKey
    CreateWithApiKeyAndModel = ClaudeAIProvider.createWithApiKeyAndModel
    // Original Haiku 3 family — `ClaudeAIProviderWire.isVisionCapable`
    // accepts sonnet/opus/fable + haiku-4/haiku-3.5 and rejects this.
    NonVisionModel = "claude-3-haiku-20240307"
}

let private currentModels =
    testList "Claude known models" [
        test "the current model family is on KnownModels, so no validator refuses it" {
            for id in
                [
                    "claude-fable-5-2"
                    "claude-opus-5-5"
                    "claude-sonnet-5-5"
                    "claude-haiku-5-5"
                ] do
                Expect.contains ClaudeAIProvider.KnownModels id $"KnownModels names {id}"
        }
        test "every known model is classified vision-capable" {
            for id in ClaudeAIProvider.KnownModels do
                Expect.isTrue (ClaudeAIProviderWire.isVisionCapable id) $"{id} takes image input"
        }
        test "the default model is a known model" {
            Expect.contains ClaudeAIProvider.KnownModels ClaudeAIProvider.DefaultModel "DefaultModel is on KnownModels"
        }
    ]

let tests = testList "Claude" [ ProviderTestPack.tests spec; currentModels ]