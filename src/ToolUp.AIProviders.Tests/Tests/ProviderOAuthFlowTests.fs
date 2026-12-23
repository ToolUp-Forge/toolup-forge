// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.AIProviders.Tests.Tests.ProviderOAuthFlowTests

open System.Collections.Concurrent
open Expecto
open ToolUp.Platform
open ToolUp.Platform.Secrets
open ToolUp.Platform.Infra
open ToolUp.Platform.Tests.Contracts

// The Claude and OpenAI reference provider flows, each bound to BOTH
// conformance packs: `IOAuthCredentialFlowContract` (the OAuth half,
// inherited) and `IProviderOAuthFlowContract` (the provider-profile half).
// What the substrate does with a connected grant is the Platform pack's,
// over a fake vendor.
//
// The token endpoint is a function, not a socket: both flows are built
// through their `createWith` constructor, which takes the `OAuthTokenPost`
// seam, so the file runs with no Anthropic or OpenAI account.

/// In-memory `ISecretStore` seeded with the deployment's OAuth client
/// credentials at whichever scope a pack drives.
type private SeededSecrets(flowNames: string list) =
    let entries = ConcurrentDictionary<string * string, string>()

    do
        // Both scope shapes the two packs use.
        for scopeId in [ "team-scope-1"; "team-team-1"; "s" ] do
            for flowName in flowNames do
                entries[(scopeId, ProviderOAuthFlow.clientIdKey flowName)] <- "client-id-value"
                entries[(scopeId, ProviderOAuthFlow.clientSecretKey flowName)] <- "client-secret-value"

    interface ISecretStore with
        member _.GetSecret(scopeId, key) = async {
            match entries.TryGetValue((scopeId, key)) with
            | true, v -> return Some v
            | _ -> return None
        }

        member _.SetSecret(scopeId, key, value) = async {
            entries[(scopeId, key)] <- value
            return Ok()
        }

        member _.DeleteSecret(scopeId, key) = async {
            entries.TryRemove((scopeId, key)) |> ignore
            return Ok()
        }

        member _.ListKeys scopeId = async {
            return
                entries.Keys
                |> Seq.filter (fun (s, _) -> s = scopeId)
                |> Seq.map snd
                |> List.ofSeq
        }

/// A token endpoint that answers with a well-formed grant. Enough for
/// both packs' happy paths.
let private grantingPost: ProviderOAuthFlow.OAuthTokenPost =
    fun _url _fields -> async {
        return Ok """{"access_token":"at-1","refresh_token":"rt-1","expires_in":3600,"token_type":"bearer"}"""
    }

let private claudeFlow (post: ProviderOAuthFlow.OAuthTokenPost) =
    ClaudeOAuth.createWith post (SeededSecrets [ ClaudeOAuth.FlowName ] :> ISecretStore) ClaudeOAuth.defaults

let private openAiFlow (post: ProviderOAuthFlow.OAuthTokenPost) =
    OpenAIOAuth.createWith post (SeededSecrets [ OpenAIOAuth.FlowName ] :> ISecretStore) OpenAIOAuth.defaults

let claudeOAuthContractTests =
    IOAuthCredentialFlowContract.tests "ClaudeOAuth" (fun () -> claudeFlow grantingPost :> IOAuthCredentialFlow)

let openAiOAuthContractTests =
    IOAuthCredentialFlowContract.tests "OpenAIOAuth" (fun () -> openAiFlow grantingPost :> IOAuthCredentialFlow)

let claudeProviderFlowContractTests =
    IProviderOAuthFlowContract.tests "ClaudeOAuth" (fun () -> claudeFlow grantingPost)

let openAiProviderFlowContractTests =
    IProviderOAuthFlowContract.tests "OpenAIOAuth" (fun () -> openAiFlow grantingPost)

let tests =
    testList "Phase 43.B — provider OAuth reference flows" [
        test "the reference flows name the AI provider descriptors a pasted-key entry would name" {
            Expect.equal
                (claudeFlow grantingPost).ProviderId
                ClaudeAIProvider.ProviderId
                "an OAuth-connected Claude entry and a pasted-key Claude entry must resolve through the same catalogue id"

            Expect.equal (openAiFlow grantingPost).ProviderId OpenAIProvider.ProviderId "same for OpenAI"
        }

        test "both reference flows declare PKCE" {
            Expect.isTrue (claudeFlow grantingPost).SupportsPkce "Claude accepts PKCE"
            Expect.isTrue (openAiFlow grantingPost).SupportsPkce "OpenAI accepts PKCE"
        }
    ]