module ToolUp.Platform.Tests.InProcess.ConfigPlaceholderValidatorTests

open System
open Expecto
open ToolUp.Platform
open ToolUp.Platform.ConfigValidation
open ToolUp.Platform.Config

// The placeholder gate quantifies over the whole registry and reads the
// process environment through the resolution seam, so every case sets the
// variables it needs and restores them. A positive case asserts that the key
// under test is absent from the refusal rather than that the result is `Ok`:
// an unrelated variable left set on the machine must not fail it.
//
// Every refusal case also asserts what the message does NOT contain. The
// value of a key still holding a placeholder is often a vault address or a
// secret's identifier, and the startup log is not where either belongs.

let private withEnvs (vars: (string * string option) list) (body: unit -> unit) =
    let prior =
        vars
        |> List.map (fun (name, _) -> name, Environment.GetEnvironmentVariable name)

    try
        for name, value in vars do
            Environment.SetEnvironmentVariable(name, Option.toObj value)

        body ()
    finally
        for name, value in prior do
            Environment.SetEnvironmentVariable(name, value)

let private validate () : ValidationResult =
    let v = ConfigPlaceholderValidator.ConfigPlaceholderValidator() :> IConfigValidator
    v.Validate() |> Async.RunSynchronously

let private expectRefusedByName (key: string) (absent: string list) (result: ValidationResult) =
    match result with
    | Error msg ->
        Expect.stringContains msg key "the refusal names the setting"

        for fragment in absent do
            Expect.isFalse (msg.Contains fragment) (sprintf "the refusal must not carry the value (found %s)" fragment)
    | other -> failtestf "expected the boot to be refused naming %s, got %A" key other

let private expectNotRefused (key: string) (result: ValidationResult) =
    match result with
    | Ok
    | Warning _ -> ()
    | Error msg -> Expect.isFalse (msg.Contains key) (sprintf "%s should not have been refused, but: %s" key msg)

let private appName = ConfigKeys.Names.appName
let private adminToken = ConfigKeys.Names.adminToken
let private markersKey = ConfigKeys.Names.configPlaceholderMarkers

[<Tests>]
let tests =
    testList "Config placeholder validator" [
        test "a provisioning placeholder refuses the boot by the setting's name, without its value" {
            withEnvs [ appName, Some "pending-operator: set the tenant name"; markersKey, None ] (fun () ->
                validate () |> expectRefusedByName appName [ "set the tenant name" ])
        }

        test "an unresolved Key Vault reference on a secret refuses by name, without the reference" {
            let reference =
                "@Microsoft.KeyVault(SecretUri=https://vault-under-test.vault.azure.net/secrets/admin-token/)"

            withEnvs [ adminToken, Some reference; markersKey, None ] (fun () ->
                validate ()
                |> expectRefusedByName adminToken [ "vault-under-test"; "SecretUri"; "admin-token/" ])
        }

        test "an unresolved App Configuration reference refuses by name, without the reference" {
            let reference =
                "@Microsoft.AppConfiguration(Endpoint=https://store-under-test.azconfig.io; Key=app-name)"

            withEnvs [ appName, Some reference; markersKey, None ] (fun () ->
                validate ()
                |> expectRefusedByName appName [ "store-under-test"; "Key=app-name" ])
        }

        test "a marker is matched whatever its case and surrounding whitespace" {
            withEnvs
                [
                    appName, Some "  @microsoft.keyvault(VaultName=v; SecretName=s)"
                    markersKey, None
                ]
                (fun () -> validate () |> expectRefusedByName appName [ "SecretName=s" ])
        }

        test "an ordinary value that merely contains a marker's word is not refused" {
            for value in
                [
                    "the pending-operator: rota"
                    "pending-operator-dashboard"
                    "notes about @Microsoft.KeyVault( references"
                ] do
                withEnvs [ appName, Some value; markersKey, None ] (fun () -> validate () |> expectNotRefused appName)
        }

        test "a marker the deployment adds refuses by name, and the built-in markers still apply" {
            withEnvs
                [
                    markersKey, Some " changeme , ,TODO:"
                    appName, Some "CHANGEME-before-go-live"
                    adminToken, Some "pending-operator:"
                ]
                (fun () ->
                    let result = validate ()
                    result |> expectRefusedByName appName [ "before-go-live" ]
                    result |> expectRefusedByName adminToken []
                    // The markers key holds the markers themselves; it is not a placeholder.
                    result |> expectNotRefused markersKey)
        }

        test "a setting the registry does not know is not inspected" {
            let unregistered = "PLACEHOLDER_TEST_UNREGISTERED_SETTING"

            withEnvs [ unregistered, Some "pending-operator:"; markersKey, None ] (fun () ->
                validate () |> expectNotRefused unregistered)
        }

        test "the marker set is the built-in set plus the trimmed, non-empty additions" {
            Expect.equal
                (ConfigPlaceholderValidator.markers (Some " TODO: ,, changeme "))
                (ConfigPlaceholderValidator.builtInMarkers @ [ "TODO:"; "changeme" ])
                "additions extend the built-in set; they never replace it"

            Expect.equal
                (ConfigPlaceholderValidator.markers None)
                ConfigPlaceholderValidator.builtInMarkers
                "unset means the built-in set alone"
        }

        test "markerOf reports the marker a value begins with, and nothing for an ordinary value" {
            let markers = ConfigPlaceholderValidator.builtInMarkers

            Expect.equal
                (ConfigPlaceholderValidator.markerOf markers "pending-operator:x")
                (Some "pending-operator:")
                "a placeholder"

            Expect.equal (ConfigPlaceholderValidator.markerOf markers "Contoso") None "an ordinary value"
            Expect.equal (ConfigPlaceholderValidator.markerOf markers "") None "an empty value"
        }
    ]