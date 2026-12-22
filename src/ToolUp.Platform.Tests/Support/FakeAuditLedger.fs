// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.Platform.Tests.Support.FakeAuditLedger

open System
open System.Security.Cryptography
open System.Text
open ToolUp.Platform
open ToolUp.Platform.Audit

// An audit ledger with nothing behind it: each row's digest covers the row and
// the digest before it, and the head is signed through the same keyed-byte seam
// a shipped ledger signs through. It is what a core case composes when it asks
// what a signer or an audit row does at a ledger, not how a ledger stores it.

/// What a check of the head found.
type LedgerHead = {
    Records: int
    Digest: string
    /// The key and scheme the head was signed under, when it was signed and
    /// the signature holds.
    Signature: (string * string) option
}

/// The rows appended so far, and the signature over the last digest.
type FakeAuditLedger() =
    let mutable digests: string list = []
    let mutable signature: (string * string * byte[]) option = None

    let head () =
        digests |> List.tryHead |> Option.defaultValue "genesis"

    /// Append `rows` in order, and sign the new head when `signer` is given.
    member _.Append(signer: IKeyedByteSigner option, rows: AuditEnvelope list) : Async<Result<unit, string>> = async {
        for row in rows do
            let bytes = Encoding.UTF8.GetBytes(sprintf "%s|%A" (head ()) row)
            digests <- Convert.ToHexString(SHA256.HashData bytes) :: digests

        match signer with
        | None ->
            signature <- None
            return Ok()
        | Some s ->
            match! s.Sign(Encoding.UTF8.GetBytes(head ())) with
            | Error e -> return Error e
            | Ok bytes ->
                signature <- Some(s.KeyId(), s.Scheme(), bytes)
                return Ok()
    }

    /// The head as it stands, its signature checked by `verifier` when it has one.
    member _.Verify(verifier: IKeyedByteVerifier option) : Async<Result<LedgerHead, string>> = async {
        let found signed = {
            Records = digests.Length
            Digest = head ()
            Signature = signed
        }

        match signature, verifier with
        | None, _ -> return Ok(found None)
        | Some _, None -> return Error "the head is signed and no verifier was given"
        | Some(keyId, scheme, bytes), Some v ->
            match! v.Verify(keyId, scheme, Encoding.UTF8.GetBytes(head ()), bytes) with
            | Ok true -> return Ok(found (Some(keyId, scheme)))
            | Ok false -> return Error "the head's signature does not hold"
            | Error e -> return Error e
    }