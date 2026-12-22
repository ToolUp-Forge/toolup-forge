// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.Platform.Tests.SessionRevocationCookieTests

open System
open System.Net
open System.Net.Http
open System.Threading
open System.Threading.Tasks
open Expecto
open Giraffe
open Microsoft.AspNetCore.Builder
open Microsoft.AspNetCore.Hosting
open Microsoft.AspNetCore.Http
open Microsoft.AspNetCore.TestHost
open Microsoft.Extensions.DependencyInjection
open Microsoft.Extensions.Hosting
open Microsoft.Extensions.Primitives
open ToolUp.Platform
open ToolUp.Platform.Auth
open ToolUp.Platform.BlobStorage
open ToolUp.Platform.Config
open ToolUp.Platform.Config.Auth
open ToolUp.Platform.Config.NotificationChannel
open ToolUp.Platform.Compose
open ToolUp.Platform.Scope
open ToolUp.Platform.Scope.SessionRegistry
open ToolUp.Platform.Tests.InProcess
open ToolUp.Platform.Tests.Support
open ToolUp.Platform.Tests.InProcess.SessionRevocationHarness

// ─── Session revocation reads the credential the provider accepted ───
//
// The provider that validated a credential stamps it on the request
// (`AcceptedCredential`), and `SessionRevocationMiddleware` derives the
// session from that stamp alone. So a token is one session whether it rides
// the `Authorization` header or the `toolup-auth-token` cookie, a revoked one
// is refused by either, and a cookie-posture sign-in has a session to list
// and revoke. Everything server-side but the sign-in is real:
// `ScopeResolutionMiddleware`, the middleware and the blob-backed registry. The
// auth-provider pack holds the shipped providers to the same cases.

// ─── The stamp itself ────────────────────────────────────────────────

let private jwtWith (jti: string) =
    let b64 (s: string) =
        Base64Url.encode (Text.Encoding.UTF8.GetBytes s)

    b64 """{"alg":"none"}""" + "." + b64 (sprintf """{"jti":"%s"}""" jti) + ".sig"

let private stampTests =
    testList "AcceptedCredential" [
        testCase "the stamp holds the credential's identity, never the credential"
        <| fun () ->
            let ctx = DefaultHttpContext()
            let token = "an-opaque-access-token"
            AcceptedCredential.stamp ctx.Items (SessionIdentity.accept (CredentialCarrier.Cookie "c") token)

            match AcceptedCredential.ofItems ctx.Items with
            | Some accepted ->
                Expect.isFalse (accepted.Identity.Contains token) "the raw token is not stored"
                Expect.equal accepted.Carrier (CredentialCarrier.Cookie "c") "the carrier is kept"
            | None -> failtest "nothing stamped"

        testCase "a JWT's identity is its jti"
        <| fun () -> Expect.equal (SessionIdentity.identityOf (jwtWith "tok-1")) "jti:tok-1" "jti wins"

        testCase "a session derived from the stamp is the one the raw credential derives"
        <| fun () ->
            // Session ids recorded before the stamp existed were derived from
            // the raw bearer; a revocation recorded then still bites.
            for credential in [ jwtWith "tok-1"; "an-opaque-access-token" ] do
                let ctx = DefaultHttpContext()

                AcceptedCredential.stamp
                    ctx.Items
                    (SessionIdentity.accept (CredentialCarrier.Header "Authorization") credential)

                Expect.equal
                    (SessionIdentity.ofAccepted (Subject.AuthenticatedUser "u") (AcceptedCredential.ofItems ctx.Items))
                    (Some(SessionIdentity.ofCredential "u" credential))
                    "the derivation is unchanged"
    ]

// ─── The StaticJwt provider ──────────────────────────────────────────

let private staticJwtSecret = "static-jwt-secret-at-least-32-bytes!"

/// An HS256 token for `user` under `secret`, with a `jti` of its own.
let private mintStaticJwt (secret: string) =
    let b64 (s: string) =
        Base64Url.encode (Text.Encoding.UTF8.GetBytes s)

    let exp = DateTimeOffset.UtcNow.AddHours(1.0).ToUnixTimeSeconds()

    let signingInput =
        b64 """{"alg":"HS256","typ":"JWT"}"""
        + "."
        + b64 (sprintf """{"sub":"%s","jti":"%s","exp":%d}""" user (Guid.NewGuid().ToString "N") exp)

    let signature =
        Base64Url.encode (
            Infra.JwtCrypto.computeHmac (Text.Encoding.UTF8.GetBytes secret) (Text.Encoding.UTF8.GetBytes signingInput)
        )

    signingInput + "." + signature

let private staticJwtProvider () : IAuthProvider =
    StaticJwtAuthProvider.StaticJwtAuthProvider(
        {
            Secret = staticJwtSecret
            Issuer = None
            Audience = None
        }
    )

let private startStaticJwt () =
    startFixtureWith (staticJwtProvider ()) (ToolUp.Platform.Testing.Fakes.standardSecretStore ())

let private staticJwtTests =
    testList "StaticJwt and passkey providers stamp the credential they accepted" [
        testCase "a StaticJwt bearer is a recorded session, refused once revoked"
        <| recordedAndRevocable startStaticJwt (fun () -> mintStaticJwt staticJwtSecret)
        testCase "a refused StaticJwt bearer stamps nothing"
        <| fun () ->
            let ctx = DefaultHttpContext()
            let forged = mintStaticJwt "another-secret-of-thirty-two-bytes!!"
            ctx.Request.Headers["Authorization"] <- StringValues("Bearer " + forged)

            staticJwtProvider().ValidateRequest(RequestContextBuilder.ofHttpContext ctx)
            |> Async.RunSynchronously
            |> ignore

            Expect.isNone (AcceptedCredential.ofItems ctx.Items) "a refused bearer is not stamped"
    ]

let private startAnySignIn () =
    startFixtureWith
        (FakeSignIn.provider [ FakeSignIn.person user ])
        (ToolUp.Platform.Testing.Fakes.standardSecretStore ())

let tests =
    testList "Phase 1293 — session revocation reads the credential the provider accepted" [
        middlewareTests startAnySignIn (fun () -> FakeSignIn.tokenFor user)
        stampTests
        staticJwtTests
    ]