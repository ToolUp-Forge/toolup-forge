// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.AuthProviders.Tests.DirectoryRoleMappingTests

open System
open System.Net.Http
open System.Text
open Expecto
open Microsoft.AspNetCore.Builder
open Microsoft.AspNetCore.Hosting
open Microsoft.AspNetCore.Http
open Microsoft.AspNetCore.TestHost
open Microsoft.Extensions.DependencyInjection
open Microsoft.Extensions.Hosting
open Giraffe
open ToolUp.Platform
open ToolUp.Platform.Auth
open ToolUp.Platform.Config.NotificationChannel
open ToolUp.Platform.Compose.Server
open ToolUp.PublicRendering
open ToolUp.Remoting.Server
open ToolUp.Platform.Infra
open ToolUp.Platform.Config
open ToolUp.Platform.Scope
open ToolUp.Platform.Compose
open ToolUp.Platform.Tests.Support
open ToolUp.Platform.Tests.InProcess
open ToolUp.Platform.Tests.InProcess.DirectoryRoleHarness

// Directory roles as the OIDC provider maps them from a real token: pages gate on
// every mapped role, an API only on one the deployment's allow-list names.

// ─── Phase 993 — directory roles gate pages; API roles need an allow-list ─
//
// Phase 987 mapped the identity provider's role and group claims onto
// `AuthenticatedUser.Roles`, which BOTH page audiences (`ScopeGated`, via
// `AccessContext.TokenRoles`) and API gates (`[<RequiresRole>]`, via
// `IAuthContext.HasRole`) read. So whoever administers the directory could
// grant API privilege by naming a role or group. Phase 993 keeps the two
// grants apart: a mapped role lands in `AuthenticatedUser.DirectoryRoles`
// (pages only) and reaches `Roles` (APIs) only when
// `ClaimMapping.ApiRoleGrants` names it.
//
// This pack tries to defeat that, at three layers:
//
//   A — the shipped claim mapping, driven directly: where each mapped role
//       lands, with and without the allow-list, and through group aliases.
//   B — the composed request pipeline: a REAL RS256 token from the mock
//       issuer, the REAL OIDC provider, the REAL `ScopeResolutionMiddleware`
//       and `AccessContext` factory for the page, and the REAL default
//       `ForgeAuthContext` resolver plus the REAL attribute classifier and
//       evaluator for the API. Nothing is injected.
//   C — fail-closed configuration: a malformed or reserved allow-list
//       refuses to build the provider, and the environment route refuses
//       startup.
//
// Which assertions go red without the fix, and which do not, is stated
// case by case. In particular a directory `PlatformAdmin` was ALREADY
// refused at `[<RequiresRole "PlatformAdmin">]` by the default resolver,
// which answers that one role from the server-resolved platform-admin
// grant (Phase 132), never from a token. It is asserted anyway — it is the
// role an attacker would reach for first — but the red-without-the-fix
// case is a deployment-defined role (`Publisher`), which the default
// resolver DOES read from `AuthenticatedUser.Roles`.

// ── A — the mapping ─────────────────────────────────────────────────

/// An UNSIGNED token around `payload` — enough for the post-validation
/// projection, which by contract reads already-trusted bytes.
let private rawToken (payload: string) =
    let enc (s: string) =
        Convert.ToBase64String(Encoding.UTF8.GetBytes s).TrimEnd('=').Replace('+', '-').Replace('/', '_')

    enc """{"alg":"RS256","kid":"k"}""" + "." + enc payload + ".sig"

let private mapWith (mapping: ClaimMapping) (payload: string) =
    let baseUser = {
        AuthenticatedUser.anonymous with
            UserId = UserId "u"
            DisplayName = "u"
    }

    match ToolUp.AuthProviders.OidcAuthProvider.applyValidatedClaimMapping mapping (rawToken payload) baseUser with
    | Ok u -> u
    | Error(claim, reason) -> failtestf "mapping refused claim %s: %s" claim reason

let private publisherAliased = {
    ClaimMapping.directoryRoles with
        GroupAliases = Map["0b3e-pub", "Publisher"]
}

let private mappingTestsOverProvider =
    testList "A — where a mapped role lands" [
        testCase "no allow-list: every mapped role is a directory role and none is an API role"
        <| fun _ ->
            // RED without the fix: 987 put both roles in `Roles`.
            let u =
                mapWith ClaimMapping.directoryRoles """{"roles":["PlatformAdmin","Publisher"],"groups":["Admin"]}"""

            Expect.equal u.DirectoryRoles [ "PlatformAdmin"; "Publisher"; "Admin" ] "pages see every mapped role"
            Expect.isEmpty u.Roles "no mapped role is an API role"

        testCase "an allow-listed role is ALSO an API role; the rest stay page-only"
        <| fun _ ->
            let mapping = {
                ClaimMapping.directoryRoles with
                    ApiRoleGrants = Set [ "Publisher" ]
            }

            let u = mapWith mapping """{"roles":["Publisher","Admin"]}"""
            Expect.equal u.Roles [ "Publisher" ] "exactly the allow-listed role"
            Expect.equal u.DirectoryRoles [ "Publisher"; "Admin" ] "pages still see both"

        testCase "a group is allow-listed by its ALIAS, never by its raw id"
        <| fun _ ->
            let byAlias = {
                publisherAliased with
                    ApiRoleGrants = Set [ "Publisher" ]
            }

            let byRawId = {
                publisherAliased with
                    ApiRoleGrants = Set [ "0b3e-pub" ]
            }

            let payload = """{"groups":["0b3e-pub"]}"""
            Expect.equal (mapWith byAlias payload).Roles [ "Publisher" ] "the alias is granted"
            Expect.isEmpty (mapWith byRawId payload).Roles "the raw id of an aliased group grants nothing"

            Expect.equal
                (mapWith byRawId payload).DirectoryRoles
                [ "Publisher" ]
                "the page role is the alias either way"

        testCase "the allow-list matches exactly, as the IdP issued the role"
        <| fun _ ->
            let mapping = {
                ClaimMapping.directoryRoles with
                    ApiRoleGrants = Set [ "Publisher" ]
            }

            Expect.isEmpty (mapWith mapping """{"roles":["publisher"]}""").Roles "case differs: not granted"

        testCase "an allow-list cannot grant a role the token does not carry"
        <| fun _ ->
            let mapping = {
                ClaimMapping.directoryRoles with
                    ApiRoleGrants = Set [ "Publisher" ]
            }

            let u = mapWith mapping """{"roles":["Reader"]}"""
            Expect.isEmpty u.Roles "nothing to grant"
    ]

let private issuer =
    lazy (MockOidcServer.start MockOidcServer.MockOidcConfig.defaults)

let private oidcConfig (mapping: ClaimMapping) : AuthConfig =
    let s = issuer.Force()

    {
        Issuer = Some s.IssuerUrl
        Audience = None
        KeySource = JwksDiscovery s.IssuerUrl
        TokenLocation = BearerOrCookie AuthSession.CookieName
        ClockSkewSeconds = None
        AcceptedAlgorithms = None
        PreferOidWhenPresent = None
        ClaimMapping = Some mapping
    }

/// Status for each `(claims, path)` cell, over the real OIDC provider.
let private statuses (mapping: ClaimMapping) (cells: ((string * obj) list * string) list) =
    let s = issuer.Force()

    let auth =
        ToolUp.AuthProviders.OidcAuthProvider.fromConfigWith (new HttpClient()) None (oidcConfig mapping)

    cells
    |> List.mapi (fun i (claims, path) -> s.MintTokenFor($"reader-{i}", claims), path)
    |> statusesUnder auth

let private directoryAdmin: (string * obj) list = [
    "roles", box [| "PlatformAdmin"; "Publisher" |]
    "groups", box [| "PlatformAdmin" |]
]

let private pipelineTests =
    testList "B — the composed pipeline" [
        testCaseAsync "mapping on, no allow-list: the directory gates pages and grants no API role"
        <| async {
            let! got =
                statuses ClaimMapping.directoryRoles [
                    directoryAdmin, "/page/PlatformAdmin"
                    directoryAdmin, "/page/Publisher"
                    directoryAdmin, "/api/AdminOnly"
                    // RED without the fix: 987 admitted this one (200).
                    directoryAdmin, "/api/PublishReport"
                ]

            Expect.equal
                got
                [ 200; 200; 403; 403 ]
                "pages admit the directory roles; neither RequiresRole gate admits them"
        }

        testCaseAsync "the falsifier: the same probe admits a role the allow-list names, and only that one"
        <| async {
            let mapping = {
                ClaimMapping.directoryRoles with
                    ApiRoleGrants = Set [ "Publisher" ]
            }

            let! got =
                statuses mapping [
                    directoryAdmin, "/api/PublishReport"
                    directoryAdmin, "/api/AdminOnly"
                    directoryAdmin, "/page/PlatformAdmin"
                    [ "roles", box [| "Reader" |] ], "/api/PublishReport"
                ]

            Expect.equal
                got
                [ 200; 403; 200; 403 ]
                "Publisher admitted at the API; PlatformAdmin still refused; a non-holder still refused"
        }

        testCaseAsync "a group aliased to an allow-listed name is admitted only through the alias"
        <| async {
            let byAlias = {
                publisherAliased with
                    ApiRoleGrants = Set [ "Publisher" ]
            }

            let byRawId = {
                publisherAliased with
                    ApiRoleGrants = Set [ "0b3e-pub" ]
            }

            let groupMember: (string * obj) list = [ "groups", box [| "0b3e-pub" |] ]
            let! aliased = statuses byAlias [ groupMember, "/api/PublishReport"; groupMember, "/page/Publisher" ]
            let! rawId = statuses byRawId [ groupMember, "/api/PublishReport"; groupMember, "/page/Publisher" ]

            Expect.equal aliased [ 200; 200 ] "the alias is allow-listed: API and page"
            Expect.equal rawId [ 403; 200 ] "the raw id is allow-listed: page only"
        }
    ]

let private providerConfigTests =
    testList "C — fail-closed configuration" [
        testCase "the OIDC provider refuses to BUILD over a refused allow-list"
        <| fun _ ->
            for grants in [ [ "PlatformAdmin" ]; [ "Report Publisher" ] ] do
                let mapping = {
                    ClaimMapping.directoryRoles with
                        ApiRoleGrants = Set grants
                }

                Expect.throwsT<ArgumentException>
                    (fun () ->
                        ToolUp.AuthProviders.OidcAuthProvider.fromConfigWith
                            (new HttpClient())
                            None
                            (oidcConfig mapping)
                        |> ignore)
                    $"{grants}: refused at construction, not at request time"
    ]

/// Phase 1049 — validate `token` through a fresh OIDC provider pointed at
/// `s`. The provider's JWKS and discovery caches are PROCESS-wide and keyed
/// by URL, so this provider shares them with every other in the run.
let private validateAgainst (s: MockOidcServer.MockOidcServer) (token: string) = async {
    use http = new HttpClient()

    let config = {
        Issuer = Some s.IssuerUrl
        Audience = None
        KeySource = JwksDiscovery s.IssuerUrl
        TokenLocation = BearerHeader
        ClockSkewSeconds = None
        AcceptedAlgorithms = None
        PreferOidWhenPresent = None
        ClaimMapping = None
    }

    let provider = ToolUp.AuthProviders.OidcAuthProvider.fromConfigWith http None config

    let ctx = DefaultHttpContext()
    ctx.Request.Headers["Authorization"] <- Microsoft.Extensions.Primitives.StringValues("Bearer " + token)
    return! provider.ValidateRequest(RequestContextBuilder.ofHttpContext ctx)
}

/// Phase 1049 — the full Platform pack starts many mock issuers on
/// OS-assigned ports, and a later issuer can be handed a port an earlier
/// one released. Its URLs must still differ, or the URL-keyed caches serve
/// it the earlier issuer's keys and every token it mints is refused (the
/// intermittent 401 in this file's composed-pipeline list). The port is
/// pinned here so the reuse is certain rather than probable.
let private reusedPortTests =
    testList "Phase 1049 — a reused port does not share cached keys" [
        testCaseAsync "a second issuer on a released port validates against its OWN keys"
        <| async {
            let first = MockOidcServer.start MockOidcServer.MockOidcConfig.defaults
            let firstUrl = first.IssuerUrl
            let port = Uri(firstUrl).Port
            let! warmed = validateAgainst first (first.MintAccessToken())
            (first :> IDisposable).Dispose()
            Expect.isOk warmed "the first issuer's token validates, warming the process-wide caches"

            use second = MockOidcServer.startOnPort MockOidcServer.MockOidcConfig.defaults port
            Expect.equal (Uri(second.IssuerUrl).Port) port "the second issuer holds the first one's port"
            let! got = validateAgainst second (second.MintAccessToken())
            Expect.isOk got "the second issuer's token validates against the second issuer's keys"
            Expect.notEqual second.IssuerUrl firstUrl "two issuers on one port never share an issuer URL"
        }
    ]

let tests =
    testList "Phase 993 — directory roles gate pages; API roles only by allow-list" [
        mappingTestsOverProvider
        pipelineTests
        providerConfigTests
        reusedPortTests
    ]