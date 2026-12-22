// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.AuthProviders.Tests.PasskeyBodyBindingTests

open System
open System.Net
open System.Net.Http
open System.Text
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open Expecto
open Microsoft.AspNetCore.Builder
open Microsoft.AspNetCore.Hosting
open Microsoft.AspNetCore.TestHost
open Microsoft.Extensions.DependencyInjection
open Microsoft.Extensions.Hosting
open Giraffe
open ToolUp.Remoting.Json.SystemTextJson
open ToolUp.Platform
open ToolUp.Platform.Auth
open ToolUp.Platform.BlobStorage
open ToolUp.Platform.Infra.DataObjectStore
open ToolUp.Platform.Infra.EntityStore
open ToolUp.Platform.Infra.IEntityStore
open ToolUp.Platform.Tests.Contracts
open ToolUp.AuthProviders.Passkey.PasskeyTypes
open ToolUp.AuthProviders.Passkey.PasskeyStores
open ToolUp.AuthProviders.Passkey.PasskeyHost
open ToolUp.Remoting.Server.Http
open ToolUp.Platform.Infra
open ToolUp.Platform.Audit
open ToolUp.Platform.Compose
open ToolUp.Platform.Tests.InProcess
open ToolUp.Platform.Tests.InProcess.HttpBodyBindingHarness

// The passkey routes bind a body the way every other route does.

// ── Section 4 — the passkey ceremony-begin endpoints ────────────────
//
// These two are the one place in the sweep where the correct answer is
// NOT a 400. A bodyless `register/begin` is how an already-signed-in
// caller adds a passkey, and a bodyless `assert/begin` is the
// usernameless (discoverable-credential) flow — both are supported, and
// both are why the handlers fall back to an empty request record rather
// than refusing. So the assertion is an EQUIVALENCE: a `null` body must
// behave exactly as no body does. Pre-763 it did not — it produced a
// null record whose first field read threw, and the endpoints answered
// 500.

let private stubFido2 () : Fido2NetLib.IFido2 =
    // Neither ceremony-BEGIN handler reaches the completion members, so
    // the canned values are unreachable placeholders rather than
    // fixtures: what these two endpoints ask of Fido2 is an options
    // object, and that is all this double promises.
    { new Fido2NetLib.IFido2 with
        member _.RequestNewCredential(_) =
            Fido2NetLib.CredentialCreateOptions(
                Rp = Fido2NetLib.PublicKeyCredentialRpEntity("example.com", "Example", ""),
                User = Fido2NetLib.Fido2User(Id = [| 0uy |], Name = "x", DisplayName = "x"),
                Challenge = [| 0uy |],
                PubKeyCredParams = ResizeArray<Fido2NetLib.PubKeyCredParam>()
            )

        member _.GetAssertionOptions(_) = Fido2NetLib.AssertionOptions()

        member _.MakeNewCredentialAsync(_, _: CancellationToken) =
            Task.FromResult(Unchecked.defaultof<Fido2NetLib.Objects.RegisteredPublicKeyCredential>)

        member _.MakeAssertionAsync(_, _: CancellationToken) =
            Task.FromResult(Unchecked.defaultof<Fido2NetLib.Objects.VerifyAssertionResult>)
    }

/// An `IAuthProvider` that reports nobody. `registerBeginHandler`
/// resolves the current user through it, and an anonymous caller with
/// no bootstrap token is exactly the case whose refusal we want to see
/// INSTEAD of a crash.
let private anonymousAuthProvider () : IAuthProvider =
    { new IAuthProvider with
        member _.GetUser(_) = async { return AuthenticatedUser.anonymous }
        member _.ValidateRequest(_) = async { return Error "anonymous" }
        member _.IsCryptographicallyVerified = true
    }

let private buildPasskey () =
    let runtime: PasskeyRuntime = {
        Config = PasskeyConfig.create "example.com" "Example" [ "https://example.com" ]
        Fido2 = stubFido2 ()
        Credentials = PasskeyCredentialStore(InMemoryBlobStorage.InMemoryBlobStorage() :> IBlobStorage)
        Challenges = InMemoryPasskeyChallengeStore()
        SecretCache = ref None
    }

    let host =
        Host
            .CreateDefaultBuilder()
            .ConfigureWebHostDefaults(fun webHost ->
                webHost
                    .UseTestServer()
                    .ConfigureServices(fun (services: IServiceCollection) ->
                        services.AddGiraffe() |> ignore
                        services.AddSingleton<PasskeyRuntime>(runtime) |> ignore
                        services.AddSingleton<IAuthProvider>(anonymousAuthProvider ()) |> ignore)
                    .Configure(fun (app: IApplicationBuilder) -> app.UseGiraffe routes)
                |> ignore)
            .Build()

    host.Start()
    host.GetTestClient(), (fun () -> host.Dispose())

let private passkeyTests =
    testList "the passkey ceremony-begin endpoints" [

        test "a null-literal register/begin body behaves exactly as no body at all" {
            let client, dispose = buildPasskey ()

            try
                let noBody = post client "/api/passkey/register/begin" ""
                let nullBody = post client "/api/passkey/register/begin" nullLiteral

                Expect.notEqual
                    nullBody.StatusCode
                    HttpStatusCode.InternalServerError
                    "pre-763 this was a 500: resolveIdentity read BootstrapToken off a null record"

                Expect.equal
                    nullBody.StatusCode
                    noBody.StatusCode
                    "a null body IS an absent body here — the empty request is the supported bodyless flow"
            finally
                dispose ()
        }

        test "a null-literal assert/begin body behaves exactly as no body at all" {
            let client, dispose = buildPasskey ()

            try
                let noBody = post client "/api/passkey/assert/begin" ""
                let nullBody = post client "/api/passkey/assert/begin" nullLiteral

                Expect.notEqual
                    nullBody.StatusCode
                    HttpStatusCode.InternalServerError
                    "pre-763 this was a 500: beginAssertion read Username off a null record"

                Expect.equal nullBody.StatusCode noBody.StatusCode "the usernameless flow is unchanged (GP 11)"
            finally
                dispose ()
        }
    ]

let tests = testList "Phase 763 — null-literal JSON body handling" [ passkeyTests ]