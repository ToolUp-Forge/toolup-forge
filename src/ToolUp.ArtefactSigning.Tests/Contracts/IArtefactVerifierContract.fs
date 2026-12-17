// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.ArtefactSigning.Tests.Contracts.IArtefactVerifierContract

open Expecto
open ToolUp.ArtefactSigning

/// What every `IArtefactVerifier` answers, however it resolves its keys:
/// from a deployment's own store, from registered public keys, or by
/// composing other verifiers.
///
/// The one answer with a meaning beyond "refused" is `UnknownKey`: it says
/// "I hold no key under that id", and it is the only answer a composition
/// (`ArtefactVerifier.firstOf`) passes on to another verifier. So a
/// verifier must give it for a key id it does not hold, and must never give
/// it for a bad signature under a key id it does.
type ArtefactVerifierFixture = {
    /// The verifier under test.
    Verifier: IArtefactVerifier
    /// Sign bytes under a key the verifier holds.
    SignHeld: byte[] -> Async<ArtefactSignature>
    /// Sign bytes under a key id the verifier does not hold.
    SignUnheld: byte[] -> Async<ArtefactSignature>
}

let private payload () : byte[] = [| for i in 0..63 -> byte (i * 11 % 256) |]

let private expectError (expected: VerificationError -> bool) (what: string) (result: Result<unit, VerificationError>) =
    match result with
    | Ok() -> failtestf "%s must be refused; it verified" what
    | Error e -> Expect.isTrue (expected e) $"{what}: got {VerificationError.describe e}"

let tests (name: string) (factory: unit -> ArtefactVerifierFixture) =
    testList $"{name} — IArtefactVerifier contract" [
        testCaseAsync "a signature under a held key verifies"
        <| async {
            let fx = factory ()
            let bytes = payload ()
            let! signature = fx.SignHeld bytes
            let! verdict = fx.Verifier.Verify(bytes, signature)
            Expect.equal verdict (Ok()) "a held key verifies its own signature"
        }

        testCaseAsync "tampered bytes under a held key are Tampered"
        <| async {
            let fx = factory ()
            let bytes = payload ()
            let! signature = fx.SignHeld bytes
            let mutated = Array.copy bytes
            mutated[0] <- mutated[0] ^^^ 0xFFuy
            let! verdict = fx.Verifier.Verify(mutated, signature)

            verdict
            |> expectError
                (function
                | Tampered -> true
                | _ -> false)
                "tampered bytes"
        }

        testCaseAsync "a tampered signature under a held key is refused, never UnknownKey"
        <| async {
            let fx = factory ()
            let bytes = payload ()
            let! signature = fx.SignHeld bytes
            let parts = signature.DetachedJws.Split('.')
            let sigBytes = JwsBuilder.base64UrlDecode parts[2]
            sigBytes[0] <- sigBytes[0] ^^^ 0xFFuy

            let tampered = {
                signature with
                    DetachedJws = parts[0] + ".." + JwsBuilder.base64UrlEncode sigBytes
            }

            let! verdict = fx.Verifier.Verify(bytes, tampered)

            verdict
            |> expectError
                (function
                | UnknownKey _ -> false
                | _ -> true)
                "a tampered signature"
        }

        testCaseAsync "a malformed signature under a held key is MalformedSignature"
        <| async {
            let fx = factory ()
            let bytes = payload ()
            let! signature = fx.SignHeld bytes

            let malformed = {
                signature with
                    DetachedJws = "not-a-detached-jws"
            }

            let! verdict = fx.Verifier.Verify(bytes, malformed)

            verdict
            |> expectError
                (function
                | MalformedSignature _ -> true
                | _ -> false)
                "a malformed signature"
        }

        testCaseAsync "a key id the verifier does not hold is UnknownKey, naming it"
        <| async {
            let fx = factory ()
            let bytes = payload ()
            let! signature = fx.SignUnheld bytes
            let! verdict = fx.Verifier.Verify(bytes, signature)
            Expect.equal verdict (Error(UnknownKey signature.KeyId)) "the fall-through answer"
        }

        testCaseAsync "stateless: the same question twice gets the same answer"
        <| async {
            let fx = factory ()
            let bytes = payload ()
            let! held = fx.SignHeld bytes
            let! unheld = fx.SignUnheld bytes
            let! first = fx.Verifier.Verify(bytes, held)
            let! second = fx.Verifier.Verify(bytes, held)
            let! firstUnheld = fx.Verifier.Verify(bytes, unheld)
            let! secondUnheld = fx.Verifier.Verify(bytes, unheld)
            Expect.equal second first "a held key"
            Expect.equal secondUnheld firstUnheld "an unheld key"
        }
    ]