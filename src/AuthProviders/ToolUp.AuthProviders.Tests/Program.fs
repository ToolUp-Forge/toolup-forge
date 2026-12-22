// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.AuthProviders.Tests.Program

open System.Reflection
open Expecto
open ToolUp.Platform.Tests.Support

let private registeredTests =
    testList "ToolUp.AuthProviders.Tests" [
        OidcAuthProviderTests.tests
        OidcAdmissionTests.tests
        OidcAuthValidatorTimeoutTests.tests
        OidcBearerStrategyTests.tests
        OidcClassifyTokenTests.tests
        OidcCoherenceValidatorTests.tests
        OidcDiagnoseTests.tests
        OidcJwksTtlTests.tests
        OidcPresetsTests.tests
        OidcRefreshPlanTests.tests
        OidcSecondaryFlowTests.tests
        OidcSignInContractTests.tests
        OidcSignInSpaPrecedenceTests.tests
        OidcStateMachineTests.tests
        OidcTracerTests.tests
        OidcThreatLensTests.tests
        FederatedClaimMappingTests.parityTests
        FederatedClaimMappingTests.negativeControlTestsOverProvider
        FederatedClaimMappingTests.boundaryDetailTestsOverProvider
        DirectoryRoleMappingTests.tests
        GatedSsrSignInTests.tests
        PublicRenderingSignInTests.tests
        StreamAuthBothSignInsTests.tests
        GitHubAuthProviderTests.tests
        GitHubAuthProviderTests.envTests
        GitHubFaultTests.tests
        GoogleDirectoryTests.tests
        GoogleIdentityCompanionTests.tests
        EntraDirectoryAudienceTests.tests
        LdapAuthProviderTests.tests
        PasskeyAuthProviderTests.tests
        PasskeyRegistrationGateTests.tests
        PasskeyBodyBindingTests.tests
        PasskeyAuditKindTests.tests
        ScimProvisioningTests.tests
        SessionRevocationProviderTests.tests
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