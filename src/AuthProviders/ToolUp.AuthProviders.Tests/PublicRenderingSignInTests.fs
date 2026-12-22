// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.AuthProviders.Tests.PublicRenderingSignInTests

open System
open System.IO
open Expecto
open Giraffe.ViewEngine
open Microsoft.AspNetCore.Http
open Microsoft.Extensions.DependencyInjection
open ToolUp.Platform
open ToolUp.Platform.Metrics
open ToolUp.Platform.Narrative
open ToolUp.PublicRendering
open ToolUp.Platform.Tests.Contracts
open ToolUp.Platform.Infra
open ToolUp.Platform.Infra.Metrics
open ToolUp.Platform.Config
open ToolUp.Platform.Scope
open ToolUp.Platform.Jobs
open ToolUp.Platform.Compose
open ToolUp.Platform.Testing
open ToolUp.Platform.Tests.Support
open ToolUp.Platform.Tests.InProcess
open ToolUp.Platform.Tests.InProcess.PublicRenderingHarness

// Public pages co-hosted with an interactive sign-in: a cold browser is sent to the
// identity provider, and a token's roles decide the gated page.

let private coHostIssuer =
    lazy (MockOidcServer.start MockOidcServer.MockOidcConfig.defaults)

/// The co-hosted application signed in to by the mock issuer's own accounts.
let private oidcCoHost (port: int) (contentRoot: string) (publicDir: string) (extensions: ComposeExtensions) =
    let s = coHostIssuer.Force()

    let auth =
        ToolUp.AuthProviders.OidcAuthProvider.fromConfigWith (new Net.Http.HttpClient()) None {
            Issuer = Some s.IssuerUrl
            Audience = None
            KeySource = JwksDiscovery s.IssuerUrl
            TokenLocation = BearerOrCookie AuthSession.CookieName
            ClockSkewSeconds = None
            AcceptedAlgorithms = None
            PreferOidWhenPresent = None
            ClaimMapping = Some ClaimMapping.directoryRoles
        }

    let signIn =
        ToolUp.AuthProviders.OidcSsrSignIn.defaults
            $"{s.IssuerUrl}/authorize"
            $"{s.IssuerUrl}/token"
            "co-host-client"
            $"http://127.0.0.1:{port}/auth/callback"

    coHostApp
        auth
        (ToolUp.AuthProviders.OidcSsrSignIn.withInteractiveSignIn (new Net.Http.HttpClient()) signIn)
        port
        contentRoot
        publicDir
        extensions

let private coHostSignInTests =
    testList "Phase 988 — a RAG app and gated SSR pages on one pipeline" [
        testCaseAsync "gated pages under the RAG root take the team app's auth context, with sign-in and token roles"
        <| withCoHost oidcCoHost (fun client -> async {
            let s = coHostIssuer.Force()
            let token sub (claims: (string * obj) list) = Some(s.MintTokenFor(sub, claims))
            let editor = token "zoe" [ "roles", box [| "editor" |] ]
            let viewer = token "yuri" [ "roles", box [| "viewer" |] ]

            let! navMembers, navMembersBody, navMembersLocation =
                coHostSend client Net.Http.HttpMethod.Get "/members" None true

            let! navEditors, _, navEditorsLocation = coHostSend client Net.Http.HttpMethod.Get "/editors" None true
            let! fetchEditors, fetchBody, _ = coHostSend client Net.Http.HttpMethod.Get "/editors" None false
            let! memberOk, memberBody, _ = coHostSend client Net.Http.HttpMethod.Get "/members" viewer true
            let! editorOk, editorBody, _ = coHostSend client Net.Http.HttpMethod.Get "/editors" editor true

            let! viewerRefused, viewerBody, viewerLocation =
                coHostSend client Net.Http.HttpMethod.Get "/editors" viewer true

            let! signIn, _, signInLocation =
                coHostSend client Net.Http.HttpMethod.Get "/auth/sign-in?returnUrl=%2Feditors" None true

            // A cold browser is sent to sign in, never handed the shell.
            Expect.equal navMembers 302 "a credential-less navigation to an Authenticated page is redirected"
            Expect.isFalse (navMembersBody.Contains shellMarker) "not answered with the shell"

            Expect.equal
                navMembersLocation
                (Some "/auth/sign-in?returnUrl=%2Fmembers")
                "to the SSR sign-in, carrying the page"

            Expect.equal navEditors 302 "and so is one to a ScopeGated page"
            Expect.equal navEditorsLocation (Some "/auth/sign-in?returnUrl=%2Feditors") "carrying that page"
            Expect.equal fetchEditors 401 "a non-navigation request keeps the bare 401"
            Expect.isFalse (fetchBody.Contains "Title-editors") "with no page content"

            // The sign-in route itself is reachable past the SPA fallback.
            Expect.equal signIn 302 "the sign-in route answers"

            Expect.isTrue
                (signInLocation
                 |> Option.exists (fun l -> l.StartsWith(s.IssuerUrl + "/authorize?")))
                "and sends the browser to the identity provider"

            // Token roles decide ScopeGated; any signed-in reader passes Authenticated.
            Expect.equal memberOk 200 "a signed-in reader reads the Authenticated page"
            Expect.stringContains memberBody "Title-members" "its content"
            Expect.equal editorOk 200 "a reader holding the directory role reads the ScopeGated page"
            Expect.stringContains editorBody "Title-editors" "its content"
            Expect.equal viewerRefused 403 "a reader without the role is refused"
            Expect.isNone viewerLocation "with no redirect back into sign-in"
            Expect.isFalse (viewerBody.Contains "Title-editors") "and no page content"
            Expect.isFalse (viewerBody.Contains shellMarker) "and not the shell"
        })
    ]

let tests = testList "PublicRendering" [ coHostSignInTests ]