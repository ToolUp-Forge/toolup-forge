module ToolUp.Platform.Tests.InProcess.FederatedIdentitySanitisationTests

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
open ToolUp.Platform.Tests.InProcess.FederatedIdentityFixtures

// ─── Negative controls ───────────────────────────────────────────────
//
// Each asserts that the refusal above is caused by the sanitisation and
// nothing else — i.e. that removing the guard would make the case go
// green. Without these, "the hostile input was refused" is satisfied
// just as well by a provider that has broken and refuses everything, or
// by a key lookup that was going to miss anyway.

let negativeControlTests =
    testList "Phase 334 — negative controls (the refusal is the sanitiser)" [

        test "CONTROL — the traversal `iss` resolves a real, strong signing key" {
            // Pre-334, `peers/{iss}/signing-key` was built from the raw
            // claim, so this token validated. The key IS present at the
            // traversal path, and it clears the strength guard — so the
            // refusal in `parityTests` cannot be "no key registered" or
            // "weak key", the two other ways that path returns
            // PeerUnauthorized.
            let traversal = "../../etc"
            let secrets = secretsFor [ traversal ]

            let resolved =
                secrets.GetSecret("_platform", $"peers/{traversal}/signing-key")
                |> Async.RunSynchronously

            Expect.equal
                resolved
                (Some signingKey)
                "the unsanitised key path the pre-334 provider would have built resolves a key — so only the shape check can be refusing the token"

            Expect.isGreaterThanOrEqual
                (Encoding.UTF8.GetByteCount signingKey)
                32
                "and that key clears the minimum signing-key strength, so the strength guard is not what refuses it either"
        }

        test "CONTROL — the same fixture accepts a benign issuer" {
            // If the harness itself were broken, every case would refuse
            // and the hostile assertions would pass vacuously.
            Expect.isTrue
                (peerAccepts "receiver-adjacent-peer")
                "a well-formed issuer validates through the identical mint→validate fixture"
        }

        test "CONTROL — a refused peer id leaves the directory untouched" {
            // `Register` returning Error is not the same claim as
            // "nothing was written". A traversal that wrote its document
            // and then reported failure would be the worst of both.
            let blobs = InMemoryBlobStorage() :> IBlobStorage
            let registry = BlobPeerRegistry(blobs) :> IPeerRegistry

            let hostile: TargetPeer = {
                Peer = {
                    PeerId = "../../_platform/secrets"
                    DisplayName = "Hostile"
                }
                BaseUrl = "https://evil.example.com"
            }

            let result = registry.Register hostile |> Async.RunSynchronously
            let listed = registry.List() |> Async.RunSynchronously

            Expect.isError result "a traversal peer id is refused registration"
            Expect.isEmpty listed "and no directory document was written anywhere"

            Expect.isNone
                (registry.Resolve hostile.Peer.PeerId |> Async.RunSynchronously)
                "nor can the same traversal id resolve one"
        }
    ]

// ─── Boundary-specific behaviour the parity table cannot express ─────

let boundaryDetailTests =
    testList "Phase 334 — boundary-specific behaviour" [

        test "a wire-supplied delegation chain hop is sanitised before its key lookup" {
            // The last hop of `DelegationChain` addresses a signing key
            // through the same interpolation as `iss`, and arrives just
            // as unverified.
            let secrets = secretsFor [ "../../etc" ]
            let provider = JwtPeerAuthProvider(secrets, "") :> IPeerAuthProvider

            let assertion: DelegatedAssertion = {
                Subject = "end-user-1"
                DelegationChain = [ "../../etc" ]
                Signature = "irrelevant-the-id-never-reaches-the-lookup"
            }

            match provider.VerifyDelegation assertion |> Async.RunSynchronously with
            | Error(PeerUnauthorized _) -> ()
            | Error e -> failtestf "Expected PeerUnauthorized, got %A" e
            | Ok() -> failtest "a traversal-shaped delegating peer must not verify"
        }

        test "a rejection reason never echoes the offending identifier" {
            // Reasons flow into logs and audit; an attacker-controlled
            // string does not belong there. Same posture as
            // `IdentitySanitiser`, which categorises rather than quotes.
            let traversal = "../../etc/passwd"
            let secrets = secretsFor [ traversal ]

            match validateTokenFrom secrets traversal |> Async.RunSynchronously with
            | Error(PeerUnauthorized reason) ->
                Expect.isFalse
                    (reason.Contains traversal)
                    "the refusal reason must not carry the rejected value into the log"
            | other -> failtestf "Expected PeerUnauthorized, got %A" other
        }
    ]