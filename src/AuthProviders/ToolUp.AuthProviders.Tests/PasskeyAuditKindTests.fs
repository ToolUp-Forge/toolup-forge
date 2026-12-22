// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.AuthProviders.Tests.PasskeyAuditKindTests

open Expecto
open ToolUp.Platform
open ToolUp.Platform.Audit
open ToolUp.AuthProviders.Passkey.PasskeyAuditEvents
open ToolUp.Platform.Tests.Support.AuditWireCorpus

// The audit kinds the passkey companion declares, held to the stored rows and to
// the registration the core pack counts them under.

let private samplesOf (kind: string) =
    corpus () |> List.filter (fst >> (=) kind) |> List.collect snd

let tests =
    testList "Phase 874 — the open audit-event registry (Phase 114 exhaustiveness)" [
        test "the passkey family registers the kinds the core registry counts" {
            Expect.equal
                (AuditEventFamily.registration PasskeyAuditEvent.family)
                passkeyRegistration
                "one registration, stated once here and once by the companion"
        }

        test "the passkey family's typed codec writes the bytes its kinds have always had" {
            for info in passkeyRegistration.Kinds do
                let samples = samplesOf info.Kind
                Expect.isNonEmpty samples (info.Kind + ": the corpus holds its rows")

                for sample in samples do
                    match AuditLog.tryDecodeAuditEvent info.Kind sample.Row with
                    | Error reason -> failtestf "%s: %s" info.Kind reason
                    | Ok decoded ->
                        let rewritten =
                            PasskeyAuditEvent.tryRead decoded
                            |> Option.map (PasskeyAuditEvent.event >> AuditLog.serialiseAuditEvent)

                        Expect.equal
                            rewritten
                            (Some sample.Row)
                            (info.Kind + ": the companion reads its event back and re-records the same bytes")
        }
    ]