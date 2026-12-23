// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.TelemetrySinks.Tests.Ga4TelemetrySinkTests

open System
open System.Net.Http
open Expecto
open ToolUp.Platform.Tests.Contracts
open ToolUp.TelemetrySinks.Ga4

// The GA4 companion's binding of the ITelemetrySink contract. The no-op default
// and an in-test recording sink bind the same contract in the Platform packs.

[<Tests>]
let tests =
    testList "Phase 163 — ITelemetrySink" [
        // GA4 companion — env-gated live arm (mirrors the storage / AI-provider
        // companions; skipped without GA4 stream credentials).
        match
            Environment.GetEnvironmentVariable "TOOLUP_GA4_MEASUREMENT_ID",
            Environment.GetEnvironmentVariable "TOOLUP_GA4_API_SECRET"
        with
        | (null | ""), _
        | _, (null | "") ->
            ptestCase "Ga4TelemetrySink — skipped (TOOLUP_GA4_MEASUREMENT_ID / _API_SECRET not set)"
            <| fun _ -> ()
        | mid, secret ->
            ITelemetrySinkContract.tests "Ga4TelemetrySink" (fun () ->
                Ga4TelemetrySink.create (new HttpClient()) mid secret)
    ]