// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.VectorStores.Tests.Program

open System.Reflection
open Expecto
open ToolUp.Platform.Tests.Support

let private registeredTests =
    testList "ToolUp.VectorStores.Tests" [
        HnswVectorStoreTests.tests
        HnswFidelityTests.tests
        PgvectorVectorStoreTests.tests
        VectorStoreBindingTests.tests
        VectorStoreBindingTests.erasureTests
        VectorStoreBindingTests.localityTests
    ]

/// The registered list plus the guard that makes an unregistered `[<Tests>]`
/// binding fail loudly instead of vanishing: this pack runs an
/// explicitly-enumerated list, not Expecto's `[<Tests>]` auto-discovery.
let allTests =
    TestRegistrationGuard.withGuard (Assembly.GetExecutingAssembly()) 0 registeredTests

// Sequenced by default - Expecto deadlocks when parallel tests write to the
// console. `--parallel` still overrides.
[<EntryPoint>]
let main argv =
    runTestsWithCLIArgs [ CLIArguments.Sequenced ] argv allTests