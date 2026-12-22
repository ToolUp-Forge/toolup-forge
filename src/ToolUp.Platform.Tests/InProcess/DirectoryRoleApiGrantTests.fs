module ToolUp.Platform.Tests.InProcess.DirectoryRoleApiGrantTests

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
open ToolUp.Platform.Tests.InProcess.DirectoryRoleHarness

let private mappingTests =
    testList "A — where a mapped role lands" [
        testCase "page roles are the API roles plus the directory roles"
        <| fun _ ->
            let u = {
                AuthenticatedUser.anonymous with
                    UserId = UserId "u"
                    Roles = [ "Publisher" ]
                    DirectoryRoles = [ "Publisher"; "Reader" ]
            }

            Expect.equal (AuthenticatedUser.pageRoles u) [ "Publisher"; "Reader" ] "union, de-duplicated"

            Expect.equal
                (AccessContext.tokenRolesFor (Subject.AuthenticatedUser "u") (AuthenticatedUser.pageRoles u))
                [ "Publisher"; "Reader" ]
                "what the AccessContext carries"
    ]

// ── C — fail-closed configuration ───────────────────────────────────

let private expectRefusedGrants (grants: string list) (needle: string) =
    match ClaimMapping.validateApiRoleGrants (Set grants) with
    | Ok() -> failtestf "%A must be refused" grants
    | Error reason -> Expect.stringContains reason needle $"{grants}: the reason names the problem"

let private withEnv (pairs: (string * string option) list) (body: unit -> unit) =
    let priors =
        pairs |> List.map (fun (n, _) -> n, Environment.GetEnvironmentVariable n)

    try
        for n, v in pairs do
            Environment.SetEnvironmentVariable(n, v |> Option.toObj)

        body ()
    finally
        for n, prior in priors do
            Environment.SetEnvironmentVariable(n, prior)

/// The `ClaimMapping` `AuthProvider.fromEnv` hands its OIDC builder, under
/// `env`. `Error` carries the startup refusal's message.
let private envMapping (env: (string * string option) list) =
    let mutable captured: AuthConfig option = None

    let capturing: AuthProvider.OidcAuthBuilder =
        fun _ config ->
            captured <- Some config

            { new IAuthProvider with
                member _.GetUser _ = async { return AuthenticatedUser.anonymous }
                member _.ValidateRequest _ = async { return Error "marker" }
                member _.IsCryptographicallyVerified = true
            }

    let mutable result = Error "not run"

    withEnv
        ([
            ConfigKeys.Names.authMode, Some "oidc"
            ConfigKeys.Names.oidcIssuer, Some "https://idp.example.com"
            ConfigKeys.Names.oidcUserIdClaim, None
            ConfigKeys.Names.oidcTenantIdClaim, None
            ConfigKeys.Names.oidcRolesClaim, None
            ConfigKeys.Names.oidcGroupsClaim, None
            ConfigKeys.Names.oidcApiRoleGrants, None
            ConfigKeys.Names.oidcAdmitTeamMembers, None
         ]
         @ env)
        (fun () ->
            result <-
                try
                    AuthProvider.fromEnv silentLogger capturing |> ignore
                    Ok(captured |> Option.bind _.ClaimMapping)
                with :? InvalidOperationException as ex ->
                    Error ex.Message)

    result

let private configTests =
    testSequenced (
        testList "C — fail-closed configuration" [
            testCase "a blank, padded or whitespace-bearing entry is refused"
            <| fun _ ->
                for grants in [ [ "" ]; [ " " ]; [ " Publisher" ]; [ "Report Publisher" ]; [ "Publisher\t" ] ] do
                    expectRefusedGrants grants "not a role name"

            testCase "TOOLUP_OIDC_ADMIT_TEAM_MEMBERS is off unless set, on when set, and refuses a typo"
            <| fun _ ->
                let read value =
                    envMapping [
                        ConfigKeys.Names.oidcRolesClaim, Some "roles"
                        ConfigKeys.Names.oidcAdmitTeamMembers, value
                    ]

                let admits =
                    function
                    | Ok(Some mapping) -> Some mapping.AdmitTeamMembers
                    | _ -> None

                Expect.equal (admits (read None)) (Some false) "off unless set"
                Expect.equal (admits (read (Some "true"))) (Some true) "on when set"
                Expect.isError (read (Some "ture")) "a typo refuses the boot"

            testCase "PlatformAdmin is refused: it is resolved server-side, never from a token"
            <| fun _ -> expectRefusedGrants [ "Publisher"; "PlatformAdmin" ] "IPlatformAdminStore"

            testCase "an exact role name is accepted, and so is the empty default"
            <| fun _ ->
                Expect.equal (ClaimMapping.validateApiRoleGrants (Set [ "Publisher"; "report.reader" ])) (Ok()) "ok"
                Expect.equal (ClaimMapping.validateApiRoleGrants ClaimMapping.none.ApiRoleGrants) (Ok()) "default"

            testCase "env: unset grants no API role"
            <| fun _ ->
                match envMapping [ ConfigKeys.Names.oidcRolesClaim, Some "roles" ] with
                | Ok(Some m) -> Expect.isEmpty m.ApiRoleGrants "no allow-list"
                | other -> failtestf "expected a mapping, got %A" other

            testCase "env: a comma-separated list is trimmed into the allow-list"
            <| fun _ ->
                match
                    envMapping [
                        ConfigKeys.Names.oidcRolesClaim, Some "roles"
                        ConfigKeys.Names.oidcApiRoleGrants, Some " Publisher , report.reader"
                    ]
                with
                | Ok(Some m) -> Expect.equal m.ApiRoleGrants (Set [ "Publisher"; "report.reader" ]) "both, trimmed"
                | other -> failtestf "expected a mapping, got %A" other

            testCase "env: malformed values refuse startup, naming the variable"
            <| fun _ ->
                for raw in [ "Publisher,,Reader"; "Publisher,"; "Report Publisher"; "PlatformAdmin" ] do
                    match
                        envMapping [
                            ConfigKeys.Names.oidcRolesClaim, Some "roles"
                            ConfigKeys.Names.oidcApiRoleGrants, Some raw
                        ]
                    with
                    | Error message -> Expect.stringContains message ConfigKeys.Names.oidcApiRoleGrants raw
                    | Ok m -> failtestf "'%s' must refuse startup; got %A" raw m

            testCase "env: an allow-list with no role or group claim to draw from refuses startup"
            <| fun _ ->
                match envMapping [ ConfigKeys.Names.oidcApiRoleGrants, Some "Publisher" ] with
                | Error message -> Expect.stringContains message ConfigKeys.Names.oidcRolesClaim "names the fix"
                | Ok m -> failtestf "must refuse startup; got %A" m
        ]
    )

let private anyProviderTests =
    testList "B — the composed pipeline, whichever provider mapped the roles" [
        testCaseAsync "a directory role opens a page and no API; an API role opens the API that names it"
        <| async {
            let auth =
                FakeSignIn.provider [
                    {
                        FakeSignIn.person "directory" with
                            DirectoryRoles = [ "PlatformAdmin"; "Publisher" ]
                    }
                    {
                        FakeSignIn.person "granted" with
                            Roles = [ "Publisher" ]
                            DirectoryRoles = [ "Publisher" ]
                    }
                ]

            let! got =
                statusesUnder auth [
                    FakeSignIn.tokenFor "directory", "/page/Publisher"
                    FakeSignIn.tokenFor "directory", "/api/PublishReport"
                    FakeSignIn.tokenFor "directory", "/api/AdminOnly"
                    FakeSignIn.tokenFor "granted", "/api/PublishReport"
                    FakeSignIn.tokenFor "granted", "/api/AdminOnly"
                ]

            Expect.equal got [ 200; 403; 403; 200; 403 ] "the directory gates pages; only a granted role gates an API"
        }
    ]

let tests =
    testList "Phase 993 — directory roles gate pages; API roles only by allow-list" [
        mappingTests
        anyProviderTests
        configTests
    ]