// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.Platform.Tests.InProcess.FederatedIdentityFixtures

open System
open System.Text
open Expecto
open ToolUp.InterPlatform
open ToolUp.Platform
open ToolUp.Platform.Auth
open ToolUp.Platform.BlobStorage
open ToolUp.Platform.Secrets
open ToolUp.Platform.Tests.Contracts.InMemoryBlobStorage
open ToolUp.Platform.Infra
open ToolUp.Platform.Config.Auth
open ToolUp.Platform.Testing

// Identity claims a federated token can carry, good and hostile.

// ─── Boundary 2 — the peer `iss` claim ───────────────────────────────

let signingKey = "federated-identity-parity-shared-signing-key-0123456789"

let receiverId: PeerIdentity = {
    PeerId = "receiver"
    DisplayName = "Receiving Deployment"
}

/// A secret store holding a strong signing key at the EXACT key path the
/// given peer id produces — including a traversal-shaped one. This is
/// what makes the refusal attributable: the lookup the provider would
/// otherwise perform resolves, so the only thing that can refuse the
/// token is the shape check on `iss`.
let secretsFor (peerIds: string seq) =
    let store = Fakes.TestSecretStore()

    for id in peerIds do
        store.Seed("_platform", $"peers/{id}/signing-key", signingKey)

    store :> ISecretStore

/// Mint through the provider's own issue path (which Phase 334 leaves
/// unguarded by design — the caller id comes from local composition, not
/// the wire), then validate through the guarded one. A raw mint is
/// avoided deliberately: hand-rolling the HMAC here would let the mint
/// and validate sides disagree about the token shape and turn a genuine
/// acceptance into a spurious refusal.
let validateTokenFrom (secrets: ISecretStore) (issuer: string) = async {
    let provider = JwtPeerAuthProvider(secrets, "") :> IPeerAuthProvider

    let caller: PeerIdentity = {
        PeerId = issuer
        DisplayName = "Calling Deployment"
    }

    match! provider.IssuePeerToken(caller, receiverId, Anonymous) with
    | Error e -> return failtestf "Expected the issue path to mint a token for '%s', got %A" issuer e
    | Ok token -> return! provider.ValidatePeerToken token
}

let peerAccepts (issuer: string) =
    async {
        let! result = validateTokenFrom (secretsFor [ issuer ]) issuer

        return
            match result with
            | Ok _ -> true
            | Error _ -> false
    }
    |> Async.RunSynchronously