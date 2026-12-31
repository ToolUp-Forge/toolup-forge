// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.DataSources.Tests.Program

open System.Reflection
open Expecto
open ToolUp.DataSources.Tests.Tests
open ToolUp.Platform.Tests.Support

let private registeredTests =
    testList "ToolUp.DataSources.Tests" [
        ConnectorSupportTests.tests
        SqlDataSourceTests.tests
        SqlBindingTests.tests
        SqlPostureTests.tests
        SqlLeastPrivilegeTests.tests
        SynapseBindingTests.tests
        SnowflakeBindingTests.tests
        BigQueryDataSourceTests.tests
        AthenaDataSourceTests.tests
        RedshiftDataSourceTests.tests
        SynapseDataSourceTests.tests
        SnowflakeDataSourceTests.tests
        CsvDataSourceTests.tests
        ExcelDataSourceTests.tests
        ParquetDataSourceTests.tests
        PayloadFormatDeclarationTests.tests
        FidelityContractTests.tests
        GoogleAnalyticsTests.tests
        DeclaredDeliveryTests.tests
        FileSourceScopeTests.tests
        ResultCapTests.tests
        AmbientCredentialTests.tests
        // the connector kit, over the seams the Platform packs define
        ExternalApiConnectorBindingTests.tests
        ToolUp.DataSources.Tests.Contracts.IExternalApiConnectorContract.kitTests
        OutboundRateBudgetTransportTests.tests
        GitHubAppFlowTests.tests
        GoogleAnalyticsConnectorTests.tests
        ParquetDatasetCodecTests.contractTests
        ParquetDatasetCodecTests.codecTests
        DeclaredDeliveryJobTests.tests
        ProviderFaultTests.tests
    ]

/// The registered list plus the guard that makes an
/// unregistered `[<Tests>]` binding fail loudly instead of vanishing:
/// this pack runs an explicitly-enumerated list, not Expecto's
/// `[<Tests>]` auto-discovery, so an attributed binding absent from
/// the list above would silently never run.
let allTests =
    TestRegistrationGuard.withGuard (Assembly.GetExecutingAssembly()) 0 registeredTests

// Sequenced by default — Expecto deadlocks when parallel tests write
// to the console. `--parallel` still overrides. See
// docs/platform/testing-conventions.md § "Every Expecto pack runs
// sequenced by default".
[<EntryPoint>]
let main argv =
    runTestsWithCLIArgs [ CLIArguments.Sequenced ] argv allTests