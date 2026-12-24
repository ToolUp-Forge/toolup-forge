// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.Platform.Tests.InProcess.ServiceAccountApiHandlerTests

open Microsoft.AspNetCore.Http
open Microsoft.Extensions.DependencyInjection
open Expecto
open ToolUp.Platform
open ToolUp.Platform.BlobStorage
open ToolUp.Platform.Config
open ToolUp.Platform.Config.TeamManagement
open ToolUp.Platform.Infra
open ToolUp.Platform.Scope
open ToolUp.Platform.Testing
open ToolUp.Platform.Tests.Contracts.InMemoryBlobStorage

// ─── IServiceAccountApi — a grant stays within the caller's own ──────
//
// A service account's token acts with the permissions the account declares,
// so an admin who could declare more than they hold would hold it one mint
// later. These tests drive the handler over the real blob-backed store: a
// refused grant is refused AND leaves the store as it was.

let private teamId = "acme"

let private teamStoreWith (role: TeamRole) : ITeamStore =
    { new ITeamStore with
        member _.GetMemberRole(_, _) = async { return Some role }
        member _.ListTeams() = failwith "not used"
        member _.GetTeam _ = failwith "not used"
        member _.CreateTeam(_, _) = failwith "not used"
        member _.DeleteTeam _ = failwith "not used"
        member _.AddMember(_, _, _) = failwith "not used"
        member _.RemoveMember(_, _) = failwith "not used"
        member _.ChangeMemberRole(_, _, _) = failwith "not used"
        member _.GetTeamsForUser _ = failwith "not used"
        member _.GetTeamMembers _ = failwith "not used"
        member _.GetActiveTeam _ = failwith "not used"
        member _.SetActiveTeam(_, _) = failwith "not used"
        member _.SetArchived(_, _) = failwith "not used"
        member _.PurgeTeam _ = failwith "not used"
        member _.PurgeUser _ = failwith "not used"
    }

let private freshStore () : IServiceAccountStore =
    ServiceAccountStore.create (InMemoryBlobStorage() :> IBlobStorage) (NoOpAuditLog()) Logger.silent

/// The API as `access` reaches it, holding `role` on the team.
let private apiAs (store: IServiceAccountStore) (role: TeamRole) (access: AccessContext) : IServiceAccountApi =
    let services =
        ServiceCollection()
            .AddSingleton<IServiceAccountStore>(store)
            .AddSingleton<ITeamStore>(teamStoreWith role)
            .AddSingleton<AccessContext>(access)
            .BuildServiceProvider()

    ServiceAccountApiHandler.serviceAccountApi (DefaultHttpContext(RequestServices = services))

let private admin = AccessContexts.teamMember "alice" teamId

/// A Team Admin restricted to `permissions`.
let private adminHolding permissions =
    AccessContexts.restrictedTo permissions admin

let private request (permissions: (string * ModulePermission list) list) : CreateServiceAccountRequest = {
    DisplayName = "ci"
    Permissions = Map.ofList permissions
}

let private everything = [ ModulePermission.Read; ModulePermission.Write; ModulePermission.Admin ]

let private expectOk message (result: Result<'T, string>) : 'T =
    match result with
    | Ok value -> value
    | Error e -> failtestf "%s: %s" message e

/// Refused by the grant bound, naming `moduleName`.
let private expectRefused (moduleName: string) (result: Result<ServiceAccount, string>) =
    match result with
    | Ok account -> failtestf "the grant must be refused; the account now declares %A" account.Permissions
    | Error e ->
        Expect.stringContains e "permissions you hold yourself" "refused by the grant bound"
        Expect.stringContains e $"'{moduleName}'" "names the module"

/// One row per rule: what the caller holds, what it asks for, and the module
/// the refusal names (`None` where the grant is allowed).
let private cases = [
    "the caller's own permission",
    adminHolding [ "Reports", [ ModulePermission.Write ] ],
    [ "Reports", [ ModulePermission.Write ] ],
    None

    "a weaker permission than the caller holds",
    adminHolding [ "Reports", [ ModulePermission.Admin ] ],
    [ "Reports", [ ModulePermission.Read; ModulePermission.Write ] ],
    None

    "a module the caller has no access to",
    adminHolding [ "Reports", [ ModulePermission.Admin ] ],
    [ "Payroll", everything ],
    Some "Payroll"

    "a module the caller holds with an empty list",
    adminHolding [ "Payroll", [] ],
    [ "Payroll", [ ModulePermission.SchemaOnly ] ],
    Some "Payroll"

    "Write where the caller holds Read",
    adminHolding [ "Payroll", [ ModulePermission.Read ] ],
    [ "Payroll", [ ModulePermission.Write ] ],
    Some "Payroll"

    "Admin where the caller holds Write",
    adminHolding [ "Payroll", [ ModulePermission.Write ] ],
    [ "Payroll", [ ModulePermission.Admin ] ],
    Some "Payroll"

    "one permission beyond the caller's among several it holds",
    adminHolding [ "Payroll", [ ModulePermission.Read ]; "Reports", [ ModulePermission.Admin ] ],
    [
        "Payroll", [ ModulePermission.Read; ModulePermission.Write ]
        "Reports", [ ModulePermission.Admin ]
    ],
    Some "Payroll"

    "anything, in a team that never configured permissions", admin, [ "Payroll", everything ], None

    "anything, by a platform administrator",
    {
        adminHolding [ "Reports", [ ModulePermission.Read ] ] with
            PlatformRole = Some PlatformRole.PlatformAdmin
    },
    [ "Payroll", everything ],
    None

    "Write on a platform write surface, which the team role confers",
    adminHolding [ "Reports", [ ModulePermission.Read ] ],
    [ WriteGate.Surface.Jobs, [ ModulePermission.Write ] ],
    None

    "Admin on a platform write surface, which the team role does not confer",
    adminHolding [ "Reports", [ ModulePermission.Read ] ],
    [ WriteGate.Surface.Jobs, [ ModulePermission.Admin ] ],
    Some WriteGate.Surface.Jobs

    "Write on a platform write surface the caller's own permissions withhold",
    adminHolding [ WriteGate.Surface.Jobs, [ ModulePermission.Read ] ],
    [ WriteGate.Surface.Jobs, [ ModulePermission.Write ] ],
    Some WriteGate.Surface.Jobs
]

let private createTests =
    testList "CreateAccount" [
        for name, caller, requested, refusedOn in cases do
            testCaseAsync name
            <| async {
                let store = freshStore ()
                let! result = (apiAs store TeamRole.Admin caller).CreateAccount(request requested)
                let! stored = store.List teamId

                match refusedOn with
                | None ->
                    let account = expectOk "the grant is within the caller's own" result
                    Expect.equal account.Permissions (Map.ofList requested) "declares what was asked for"
                    Expect.equal stored [ account ] "stored"
                | Some moduleName ->
                    expectRefused moduleName result
                    Expect.isEmpty stored "no account was created"
            }
    ]

let private updateTests =
    testList "SetAccountPermissions" [
        for name, caller, requested, refusedOn in cases do
            testCaseAsync name
            <| async {
                let store = freshStore ()

                let! created = (apiAs store TeamRole.Admin admin).CreateAccount(request [ "Seed", everything ])
                let account = expectOk "an unrestricted admin seeds the account" created

                let! result =
                    (apiAs store TeamRole.Admin caller).SetAccountPermissions(account.AccountId, Map.ofList requested)

                let! stored = store.Get(teamId, account.AccountId)

                match refusedOn with
                | None ->
                    let updated = expectOk "the grant is within the caller's own" result
                    Expect.equal updated.Permissions (Map.ofList requested) "declares what was asked for"
                    Expect.equal stored (Ok updated) "stored"
                | Some moduleName ->
                    expectRefused moduleName result
                    Expect.equal stored (Ok account) "the account is unchanged"
            }
    ]

let private orderTests =
    testList "the other gates" [
        testCaseAsync "a team Member is refused on its role, whatever it asks for"
        <| async {
            let! result =
                (apiAs (freshStore ()) TeamRole.Member (adminHolding []))
                    .CreateAccount(request [ "Payroll", everything ])

            match result with
            | Ok _ -> failtest "a Member manages no service account"
            | Error e -> Expect.stringContains e "Only team owners and admins" "the role gate answers first"
        }

        testCaseAsync "an empty permission set is still refused by the store"
        <| async {
            let! result = (apiAs (freshStore ()) TeamRole.Admin (adminHolding [])).CreateAccount(request [])

            match result with
            | Ok _ -> failtest "an account declaring nothing would be unrestricted"
            | Error e -> Expect.stringContains e "at least one module permission" "the store's own refusal"
        }

        testCaseAsync "disabling an account that declares more than the caller holds is allowed"
        <| async {
            let store = freshStore ()
            let! created = (apiAs store TeamRole.Admin admin).CreateAccount(request [ "Payroll", everything ])
            let account = expectOk "seeded" created

            let! disabled =
                (apiAs store TeamRole.Admin (adminHolding []))
                    .SetAccountStatus(account.AccountId, ServiceAccountStatus.Disabled)

            Expect.equal
                (expectOk "disabled" disabled).Status
                ServiceAccountStatus.Disabled
                "the kill switch grants nothing"
        }
    ]

let tests =
    testList "ServiceAccountApiHandler — grants within the caller's own permissions" [
        createTests
        updateTests
        orderTests
    ]