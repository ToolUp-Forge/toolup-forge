// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.Platform.Tests.Support.FakeSignIn

open System
open Microsoft.AspNetCore.Http
open ToolUp.Platform
open ToolUp.Platform.Auth
open ToolUp.Platform.Compose
open ToolUp.Platform.Scope
open ToolUp.Platform.Scope.SessionRegistry

// A sign-in with no identity provider behind it: a credential names a person, and
// the provider answers whoever was declared under that name. It is what a core
// case composes when it asks what the platform does with a signed-in principal,
// and nothing about how a companion signs one in.

/// A person with nothing granted.
let person (userId: string) : AuthenticatedUser = {
    AuthenticatedUser.anonymous with
        UserId = UserId userId
        DisplayName = userId
}

/// A credential for `userId`, distinct on every call: two sign-ins, two sessions.
let tokenFor (userId: string) : string =
    userId + "." + Guid.NewGuid().ToString "N"

/// Reads the bearer header, then the session cookie, and stamps the credential it
/// accepted. A credential naming nobody in `people` is refused.
let provider (people: AuthenticatedUser list) : IAuthProvider =
    let known = people |> List.map (fun p -> p.UserId.Value, p) |> Map.ofList

    let presented (http: HttpContext) =
        match string http.Request.Headers["Authorization"] with
        | header when header.StartsWith("Bearer ", StringComparison.Ordinal) ->
            Some(CredentialCarrier.Header "Authorization", header.Substring 7)
        | _ ->
            match http.Request.Cookies.TryGetValue AuthSession.CookieName with
            | true, token -> Some(CredentialCarrier.Cookie AuthSession.CookieName, token)
            | _ -> None

    let accepted (rc: RequestContext) =
        let http = RequestContext.value rc :?> HttpContext

        match presented http with
        | None -> Error "no credential"
        | Some(carrier, token) ->
            match Map.tryFind (token.Split('.')[0]) known with
            | None -> Error "nobody by that name"
            | Some who ->
                AcceptedCredential.stamp http.Items (SessionIdentity.accept carrier token)
                Ok who

    { new IAuthProvider with
        member _.GetUser rc = async { return accepted rc |> Result.defaultValue AuthenticatedUser.anonymous }
        member _.ValidateRequest rc = async { return accepted rc }
        member _.IsCryptographicallyVerified = true
    }