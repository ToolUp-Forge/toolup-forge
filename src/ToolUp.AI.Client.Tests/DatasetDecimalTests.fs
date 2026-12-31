// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

/// The dataset decimal's bridge to the host decimal, as Fable runs it.
module ToolUp.AI.Client.Tests.DatasetDecimalTests

open ToolUp.Platform
open ToolUp.AI.Client.Tests.NodeTest

let tests =
    testList "Dataset decimal" [
        testCase "a value the host decimal holds converts exactly" (fun () ->
            Expect.isTrue (DatasetDecimal.tryToDecimal "-12.5" = Some -12.5m) "a short fraction"
            Expect.isTrue (DatasetDecimal.tryToDecimal "-0.05" = Some -0.05m) "a small negative amount"
            Expect.isTrue (DatasetDecimal.tryToDecimal "0" = Some 0m) "zero")

        testCase "a digit after thirty zeros is refused, and the parse returns" (fun () ->
            let text = "0." + String.replicate 30 "0" + "1"
            Expect.isTrue (DatasetDecimal.tryToDecimal text = None) "below the host decimal's smallest step")
    ]