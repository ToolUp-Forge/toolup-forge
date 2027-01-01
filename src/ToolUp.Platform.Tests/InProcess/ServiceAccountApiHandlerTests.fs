// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.Platform.Tests.InProcess.ServiceAccountApiHandlerTests

open System.IO
open System.Text
open System.Text.Json
open System.Threading.Tasks
open Expecto
open Giraffe
open Microsoft.AspNetCore.Builder
open Microsoft.AspNetCore.Http
open Microsoft.Extensions.DependencyInjection
open ToolUp.Platform
open ToolUp.Platform.BlobStorage
open ToolUp.Platform.Compose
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
// later. The same holds for minting on, or re-enabling, an account somebody
// else declared. These tests drive the handler over the real blob-backed
// store: a refused call is refused AND leaves the store as it was. The last
// list posts to the composed router, whose mount answers the refusal 403.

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

/// A request from `access`, holding `role` on the team.
let private requestFrom (store: IServiceAccountStore) (role: TeamRole) (access: AccessContext) : HttpContext =
    let services =
        ServiceCollection()
            .AddSingleton<IServiceAccountStore>(store)
            .AddSingleton<ITeamStore>(teamStoreWith role)
            .AddSingleton<AccessContext>(access)
            .AddSingleton<ILogger>(Logger.silent)
            .AddGiraffe()
            .BuildServiceProvider()

    DefaultHttpContext(RequestServices = services)

/// The API as `access` reaches it, holding `role` on the team.
let private apiAs store role access : IServiceAccountApi =
    ServiceAccountApiHandler.serviceAccountApi (requestFrom store role access)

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

/// Refused by the bound, naming `moduleName`: raised to the mount, which
/// answers it 403, and never returned as the contract's `Error` (a 200).
let private expectRefused (moduleName: string) (call: Async<Result<'T, string>>) : Async<unit> = async {
    match! Async.Catch call with
    | Choice1Of2 answer -> failtestf "the call must be refused; it answered %A" answer
    | Choice2Of2 refusal ->
        Expect.stringContains refusal.Message "permissions you hold yourself" "refused by the bound"
        Expect.stringContains refusal.Message $"'{moduleName}'" "names the module"
}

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

    // Only the known surfaces are reserved. Anything else that starts with an
    // underscore is a module like any other.
    "Write on a consumer module named with a leading underscore",
    adminHolding [ "Reports", [ ModulePermission.Read ] ],
    [ "_something", [ ModulePermission.Write ] ],
    Some "_something"

    "Write on a name in the platform's namespace that is no known surface",
    adminHolding [ "Reports", [ ModulePermission.Read ] ],
    [ "_platform.something", [ ModulePermission.Write ] ],
    Some "_platform.something"

    "a consumer module named with a leading underscore, which the caller holds",
    adminHolding [ "_something", [ ModulePermission.Write ] ],
    [ "_something", [ ModulePermission.Write ] ],
    None

    // Names are compared exactly, so a variant spelling is a different module.
    for variant in [ "payroll"; "Payroll " ] do
        $"Read on '{variant}', a variant spelling of a module the caller holds",
        adminHolding [ "Payroll", everything ],
        [ variant, [ ModulePermission.Read ] ],
        Some variant

    for variant in [ "_Platform.Jobs"; WriteGate.Surface.Jobs + " " ] do
        $"Write on '{variant}', a variant spelling of a platform write surface",
        adminHolding [ "Reports", [ ModulePermission.Read ] ],
        [ variant, [ ModulePermission.Write ] ],
        Some variant

    for surface in
        [
            WriteGate.Surface.Configuration
            WriteGate.Surface.DataSources
            WriteGate.Surface.DataMigrations
            WriteGate.Surface.FeatureFlags
            WriteGate.Surface.Maintenance
            WriteGate.Surface.ModelExecution
            WriteGate.Surface.ModuleVisibility
            WriteGate.Surface.UserSchemas
        ] do
        $"Write on '{surface}', a platform write surface",
        adminHolding [],
        [ surface, [ ModulePermission.Write ] ],
        None
]

/// An account declaring `permissions`, made by an admin nothing restricts.
let private seed (store: IServiceAccountStore) permissions : Async<ServiceAccount> = async {
    let! created = (apiAs store TeamRole.Admin admin).CreateAccount(request permissions)
    return expectOk "an unrestricted admin seeds the account" created
}

let private mintOn (accountId: string) : MintServiceAccountTokenRequest = {
    AccountId = accountId
    DisplayName = "ci-token"
    ExpiresAt = None
}

let private createTests =
    testList "CreateAccount" [
        for name, caller, requested, refusedOn in cases do
            testCaseAsync name
            <| async {
                let store = freshStore ()
                let call = (apiAs store TeamRole.Admin caller).CreateAccount(request requested)

                match refusedOn with
                | None ->
                    let! result = call
                    let account = expectOk "the grant is within the caller's own" result
                    Expect.equal account.Permissions (Map.ofList requested) "declares what was asked for"
                    let! stored = store.List teamId
                    Expect.equal stored [ account ] "stored"
                | Some moduleName ->
                    do! expectRefused moduleName call
                    let! stored = store.List teamId
                    Expect.isEmpty stored "no account was created"
            }
    ]

let private updateTests =
    testList "SetAccountPermissions" [
        for name, caller, requested, refusedOn in cases do
            testCaseAsync name
            <| async {
                let store = freshStore ()
                let! account = seed store [ "Seed", everything ]

                let call =
                    (apiAs store TeamRole.Admin caller).SetAccountPermissions(account.AccountId, Map.ofList requested)

                match refusedOn with
                | None ->
                    let! result = call
                    let updated = expectOk "the grant is within the caller's own" result
                    Expect.equal updated.Permissions (Map.ofList requested) "declares what was asked for"
                    let! stored = store.Get(teamId, account.AccountId)
                    Expect.equal stored (Ok updated) "stored"
                | Some moduleName ->
                    do! expectRefused moduleName call
                    let! stored = store.Get(teamId, account.AccountId)
                    Expect.equal stored (Ok account) "the account is unchanged"
            }
    ]

let private mintTests =
    testList "MintToken" [
        for name, caller, declared, refusedOn in cases do
            testCaseAsync $"on an account declaring {name}"
            <| async {
                let store = freshStore ()
                let! account = seed store declared
                let call = (apiAs store TeamRole.Admin caller).MintToken(mintOn account.AccountId)

                match refusedOn with
                | None ->
                    let! result = call
                    let minted = expectOk "the account is within the caller's own" result
                    Expect.equal minted.Token.AccountId account.AccountId "a token of that account"
                | Some moduleName ->
                    do! expectRefused moduleName call
                    let! tokens = store.ListTokens(teamId, account.AccountId)
                    Expect.isEmpty tokens "no token was minted"
            }

        testCaseAsync "on an account that does not exist is still answered by the store's words"
        <| async {
            let! result = (apiAs (freshStore ()) TeamRole.Admin (adminHolding [])).MintToken(mintOn "sa-none")

            match result with
            | Ok _ -> failtest "there is no account to mint on"
            | Error e -> Expect.stringContains e "No such service account" "the store's own refusal"
        }
    ]

let private enableTests =
    testList "SetAccountStatus to Active" [
        for name, caller, declared, refusedOn in cases do
            testCaseAsync $"on an account declaring {name}"
            <| async {
                let store = freshStore ()
                let! account = seed store declared
                let! _ = store.SetStatus(teamId, account.AccountId, ServiceAccountStatus.Disabled, UserId "bob")

                let call =
                    (apiAs store TeamRole.Admin caller).SetAccountStatus(account.AccountId, ServiceAccountStatus.Active)

                match refusedOn with
                | None ->
                    let! result = call
                    let enabled = expectOk "the account is within the caller's own" result
                    Expect.equal enabled.Status ServiceAccountStatus.Active "re-enabled"
                | Some moduleName ->
                    do! expectRefused moduleName call
                    let! stored = store.Get(teamId, account.AccountId)

                    Expect.equal
                        (stored |> Result.map _.Status)
                        (Ok ServiceAccountStatus.Disabled)
                        "the account stays disabled"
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

        testCaseAsync "a module with an empty permission list passes the bound and is refused by the store"
        <| async {
            let store = freshStore ()
            let! account = seed store [ "Reports", [ ModulePermission.Read ] ]
            let api = apiAs store TeamRole.Admin (adminHolding [])
            let! created = api.CreateAccount(request [ "Payroll", [] ])
            let! updated = api.SetAccountPermissions(account.AccountId, Map.ofList [ "Payroll", [] ])

            for answer in [ created; updated ] do
                match answer with
                | Ok _ -> failtest "a module mapped to no permission is not a declaration"
                | Error e -> Expect.stringContains e "at least one module permission" "the store's own refusal"

            let! stored = store.List teamId
            Expect.equal stored [ account ] "nothing was created and the account is unchanged"
        }

        testCaseAsync "a user in their personal scope, which nothing restricts, may declare and use anything"
        <| async {
            let store = freshStore ()
            let alice = AccessContexts.user "alice"
            // The team role is one that manages nothing: a personal scope has no
            // team, so it is never read.
            let api = apiAs store TeamRole.Member alice
            let! created = api.CreateAccount(request [ "Payroll", everything ])
            let account = expectOk "the user owns the scope" created

            Expect.equal
                (Some account.ScopeId)
                (AccessContext.configScope alice |> Option.map _.ScopeId)
                "the account is in the user's own scope"

            let wider = Map.ofList [ "Payroll", everything; WriteGate.Surface.Jobs, everything ]
            let! updated = api.SetAccountPermissions(account.AccountId, wider)
            Expect.equal (expectOk "permissions replaced" updated).Permissions wider "declares what was asked for"

            let! minted = api.MintToken(mintOn account.AccountId)

            Expect.equal (expectOk "minted" minted).Token.AccountId account.AccountId "a token of that account"

            let! _ = api.SetAccountStatus(account.AccountId, ServiceAccountStatus.Disabled)
            let! enabled = api.SetAccountStatus(account.AccountId, ServiceAccountStatus.Active)
            Expect.equal (expectOk "enabled" enabled).Status ServiceAccountStatus.Active "re-enabled"
        }

        testCaseAsync "disabling an account that declares more than the caller holds is allowed"
        <| async {
            let store = freshStore ()
            let! account = seed store [ "Payroll", everything ]

            let! disabled =
                (apiAs store TeamRole.Admin (adminHolding []))
                    .SetAccountStatus(account.AccountId, ServiceAccountStatus.Disabled)

            Expect.equal
                (expectOk "disabled" disabled).Status
                ServiceAccountStatus.Disabled
                "the kill switch grants nothing"
        }
    ]

/// The routes a deployment with service accounts on serves, as `compose`
/// builds them.
let private composedRouter: HttpHandler =
    let config = {
        ServerConfig.defaults with
            Stores = {
                ServerConfig.defaults.Stores with
                    ServiceAccounts = EnabledServiceAccounts
            }
    }

    let built =
        BuildRouteHandlers.buildRouteHandlers config [] [] ComposeExtensions.empty [] None NoNotifications None None

    built.Router []

/// POST one method to the composed router, as `access` in the role of a team
/// Admin. Returns the status and the body.
let private post (store: IServiceAccountStore) (access: AccessContext) (methodName: string) (body: string) = async {
    let ctx = requestFrom store TeamRole.Admin access

    AccessContext.stamp ctx.Items {
        access with
            User = {
                Auth.AuthenticatedUser.anonymous with
                    UserId = UserId access.UserId
            }
    }

    ctx.Request.Method <- "POST"
    ctx.Request.Path <- PathString(ServiceAccountApi.routeBuilder "IServiceAccountApi" methodName)
    ctx.Request.ContentType <- "application/json"
    ctx.Request.Body <- new MemoryStream(Encoding.UTF8.GetBytes body)
    use answer = new MemoryStream()
    ctx.Response.Body <- answer

    let! handled = composedRouter (Some >> Task.FromResult) ctx |> Async.AwaitTask
    Expect.isSome handled "the composition serves the route"
    return ctx.Response.StatusCode, Encoding.UTF8.GetString(answer.ToArray())
}

/// Each bounded method with its request body over a disabled-or-active
/// account declaring `Write` on `Payroll`.
let private boundedCalls = [
    "CreateAccount",
    ServiceAccountStatus.Active,
    fun (_: string) -> """[{"DisplayName":"ci","Permissions":{"Payroll":["Write"]}}]"""

    "SetAccountPermissions",
    ServiceAccountStatus.Active,
    fun accountId -> $"""[["{accountId}",{{"Payroll":["Write"]}}]]"""

    "MintToken",
    ServiceAccountStatus.Active,
    fun accountId -> $"""[{{"AccountId":"{accountId}","DisplayName":"ci-token","ExpiresAt":null}}]"""

    "SetAccountStatus", ServiceAccountStatus.Disabled, fun accountId -> $"""[["{accountId}","Active"]]"""
]

let private statusTests =
    testList "over HTTP, through the composed router" [
        for methodName, status, body in boundedCalls do
            let call caller = async {
                let store = freshStore ()
                let! account = seed store [ "Payroll", [ ModulePermission.Write ] ]
                let! _ = store.SetStatus(teamId, account.AccountId, status, UserId "bob")
                return! post store caller methodName (body account.AccountId)
            }

            testCaseAsync $"{methodName} beyond the caller's permissions is 403"
            <| async {
                let! status, answer = call (adminHolding [ "Payroll", [ ModulePermission.Read ] ])
                Expect.equal status StatusCodes.Status403Forbidden "a refused grant is 403"
                use doc = JsonDocument.Parse answer
                let error = doc.RootElement.GetProperty("error").GetString()
                Expect.stringContains error "You do not hold Write on 'Payroll'" "the body says what is missing"
            }

            testCaseAsync $"{methodName} within the caller's permissions is 200"
            <| async {
                let! status, answer = call (adminHolding [ "Payroll", [ ModulePermission.Write ] ])
                Expect.equal status StatusCodes.Status200OK "answered"
                Expect.stringContains answer "Ok" "the contract's Ok"
            }

        testCaseAsync "a fault is still 500, with nothing of the exception, not a refusal"
        <| async {
            let faulting =
                { new IServiceAccountStore with
                    member _.List _ =
                        raise (System.UnauthorizedAccessException "secret path")

                    member _.Create _ = failwith "not used"
                    member _.Get(_, _) = failwith "not used"
                    member _.SetStatus(_, _, _, _) = failwith "not used"
                    member _.SetPermissions(_, _, _, _) = failwith "not used"
                    member _.MintToken _ = failwith "not used"
                    member _.ListTokens(_, _) = failwith "not used"
                    member _.RevokeToken(_, _, _) = failwith "not used"
                    member _.ValidateToken _ = failwith "not used"
                }

            let! status, answer = post faulting admin "ListAccounts" "[]"
            Expect.equal status StatusCodes.Status500InternalServerError "a store fault is the server's"
            Expect.isFalse (answer.Contains "secret path") "and says nothing of itself"
        }
    ]

/// Blob storage over `inner` on which another administrator acts at a chosen
/// moment: `afterRead n` runs once the `n`-th read of an account has been
/// taken and before the reader has it, so the reader holds what was there
/// before the act. `conditional` is whether the storage offers conditional
/// writes.
type private InterleavedStorage(inner: InMemoryBlobStorage, conditional: bool, afterRead: int -> Async<unit>) =
    let blob = inner :> IBlobStorage
    let cas = inner :> IConditionalBlobStorage
    let mutable reads = 0

    let interleave (blobName: string) (read: Async<'T>) = async {
        let! answer = read

        if blobName.Contains "/accounts/" then
            reads <- reads + 1
            do! afterRead reads

        return answer
    }

    /// The reads of an account so far.
    member _.Reads = reads

    interface IConditionalWriteCapability with
        member _.HonoursConditionalWrites = conditional

    interface IConditionalBlobStorage with
        member _.DownloadWithETag(container, blobName) =
            interleave blobName (cas.DownloadWithETag(container, blobName))

        member _.UploadWithETag(container, blobName, content, condition) =
            cas.UploadWithETag(container, blobName, content, condition)

    interface IBlobStorage with
        member _.Download(container, blobName) =
            interleave blobName (blob.Download(container, blobName))

        member _.Upload(container, blobName, content) =
            blob.Upload(container, blobName, content)

        member _.Delete(container, blobName) = blob.Delete(container, blobName)
        member _.List(container, prefix) = blob.List(container, prefix)
        member _.Exists(container, blobName) = blob.Exists(container, blobName)
        member _.GetMetadata(container, blobName) = blob.GetMetadata(container, blobName)

        member _.DownloadRange(container, blobName, offset, length) =
            blob.DownloadRange(container, blobName, offset, length)

        member _.CanComposeFrom = blob.CanComposeFrom

        member _.ComposeFrom(container, target, sources) =
            blob.ComposeFrom(container, target, sources)

        member _.Erase(container, prefix, policy, dryRun) =
            blob.Erase(container, prefix, policy, dryRun)

/// An account another administrator keeps changing. `Store` is the built-in
/// store the request reaches; `Direct` is the same data, seen without the
/// interleaving.
type private Interleaving = {
    Account: ServiceAccount
    Store: IServiceAccountStore
    Direct: IServiceAccountStore
    Storage: InterleavedStorage
}

/// An account declaring `declared`, whose permissions another administrator
/// replaces with `change n` after its `n`-th read.
let private interleaving conditional status declared (change: int -> (string * ModulePermission list) list option) = async {
    let inner = InMemoryBlobStorage()

    let storeOver storage =
        ServiceAccountStore.create storage (NoOpAuditLog()) Logger.silent

    let direct = storeOver inner
    let! account = seed direct declared
    let! _ = direct.SetStatus(teamId, account.AccountId, status, UserId "bob")

    let storage =
        InterleavedStorage(
            inner,
            conditional,
            fun read -> async {
                match change read with
                | None -> ()
                | Some permissions ->
                    let! changed =
                        direct.SetPermissions(teamId, account.AccountId, Map.ofList permissions, UserId "bob")

                    Expect.isOk changed "the other administrator's change is stored"
            }
        )

    return {
        Account = account
        Store = storeOver storage
        Direct = direct
        Storage = storage
    }
}

let private narrow = [ "Reports", [ ModulePermission.Read ] ]
let private wide = [ "Reports", [ ModulePermission.Read ]; "Payroll", everything ]

/// Holds all of `narrow` and nothing of what `wide` adds.
let private narrowAdmin = adminHolding [ "Reports", [ ModulePermission.Admin ] ]

let private widenedAfter (read: int) (n: int) = if n = read then Some wide else None

let private interleavedTests =
    testList "an account another administrator changes during the call" [
        let bodyOf methodName =
            boundedCalls
            |> List.pick (fun (name, _, body) -> if name = methodName then Some body else None)

        let expect403 (methodName: string) (raced: Interleaving) = async {
            let! status, answer = post raced.Store narrowAdmin methodName (bodyOf methodName raced.Account.AccountId)
            Expect.equal status StatusCodes.Status403Forbidden $"refused; the body was {answer}"
            use doc = JsonDocument.Parse answer
            let error = doc.RootElement.GetProperty("error").GetString()
            Expect.stringContains error "permissions you hold yourself. You do not hold" "the bound's own sentence"
            Expect.stringContains error "'Payroll'" "naming what the wider account declares"

            let! stored = raced.Direct.Get(teamId, raced.Account.AccountId)
            Expect.equal (stored |> Result.map _.Permissions) (Ok(Map.ofList wide)) "the account was widened"
            return stored
        }

        for conditional in [ true; false ] do
            let over =
                if conditional then
                    "conditional writes"
                else
                    "no conditional writes"

            testCaseAsync $"a mint is refused 403 when it was widened after the check, over {over}"
            <| async {
                let! raced = interleaving conditional ServiceAccountStatus.Active narrow (widenedAfter 1)
                let! _ = expect403 "MintToken" raced
                let! tokens = raced.Direct.ListTokens(teamId, raced.Account.AccountId)
                Expect.isEmpty tokens "no token was minted"
            }

            testCaseAsync $"a re-enable is refused 403 when it was widened after the check, over {over}"
            <| async {
                let! raced = interleaving conditional ServiceAccountStatus.Disabled narrow (widenedAfter 1)
                let! stored = expect403 "SetAccountStatus" raced

                Expect.equal
                    (stored |> Result.map _.Status)
                    (Ok ServiceAccountStatus.Disabled)
                    "the account stays disabled"
            }

        testCaseAsync "a re-enable is refused 403 when it was widened after the write's own read"
        <| async {
            let! raced = interleaving true ServiceAccountStatus.Disabled narrow (widenedAfter 2)
            let! stored = expect403 "SetAccountStatus" raced
            Expect.equal (stored |> Result.map _.Status) (Ok ServiceAccountStatus.Disabled) "the account stays disabled"
        }

        testCaseAsync "a re-enable over no conditional writes never enables what was not checked"
        <| async {
            // Without conditional writes the change made between the write's
            // read and the write is lost, as it is for every document there;
            // what is enabled is still what was checked.
            let! raced = interleaving false ServiceAccountStatus.Disabled narrow (widenedAfter 2)
            let api = apiAs raced.Store TeamRole.Admin narrowAdmin
            let! enabled = api.SetAccountStatus(raced.Account.AccountId, ServiceAccountStatus.Active)
            expectOk "what was checked is within the caller's own" enabled |> ignore
            Expect.equal raced.Storage.Reads 2 "the change was made after the write's read"
            let! stored = raced.Direct.Get(teamId, raced.Account.AccountId)
            Expect.equal (stored |> Result.map _.Permissions) (Ok(Map.ofList narrow)) "enabled with what was checked"
        }

        testCaseAsync "a mint whose own read came before the widening makes a token of what was checked"
        <| async {
            let! raced = interleaving true ServiceAccountStatus.Active narrow (widenedAfter 2)
            let! minted = (apiAs raced.Store TeamRole.Admin narrowAdmin).MintToken(mintOn raced.Account.AccountId)
            let secret = (expectOk "what was checked is within the caller's own" minted).Secret
            let! stored = raced.Direct.Get(teamId, raced.Account.AccountId)
            Expect.equal (stored |> Result.map _.Permissions) (Ok(Map.ofList wide)) "the account was widened"
            let! principal = raced.Direct.ValidateToken secret

            Expect.equal
                (principal |> Result.map _.Permissions)
                (Ok(Map.ofList narrow))
                "the token acts with what was checked, not with what was added"
        }

        testCaseAsync "a change that stays within the caller's own permissions does not refuse the mint"
        <| async {
            let changed = [ "Reports", [ ModulePermission.Write ] ]

            let! raced =
                interleaving true ServiceAccountStatus.Active narrow (fun n -> if n = 1 then Some changed else None)

            let! minted = (apiAs raced.Store TeamRole.Admin narrowAdmin).MintToken(mintOn raced.Account.AccountId)
            expectOk "checked again and allowed" minted |> ignore
            let! tokens = raced.Direct.ListTokens(teamId, raced.Account.AccountId)
            Expect.equal (tokens |> List.map _.ScopeSnapshot) [ Map.ofList changed ] "a token of the changed account"
        }

        testCaseAsync "a mint on an account that changes at every read ends, without a token"
        <| async {
            let other = [ "Reports", [ ModulePermission.Write ] ]

            let! raced =
                interleaving true ServiceAccountStatus.Active narrow (fun n ->
                    Some(if n % 2 = 1 then other else narrow))

            let! result = (apiAs raced.Store TeamRole.Admin narrowAdmin).MintToken(mintOn raced.Account.AccountId)

            match result with
            | Ok _ -> failtest "no attempt saw the account it was checked against"
            | Error e -> Expect.stringContains e "try again" "the caller is told what to do"

            Expect.isLessThan raced.Storage.Reads 10 "a bounded number of attempts"
            let! tokens = raced.Direct.ListTokens(teamId, raced.Account.AccountId)
            Expect.isEmpty tokens "no token was minted"
        }
    ]

/// A deployment's own store, written before the guarded writes existed.
type private StoreWithoutGuardedWrites(inner: IServiceAccountStore) =
    interface IServiceAccountStore with
        member _.Create request = inner.Create request
        member _.Get(scopeId, accountId) = inner.Get(scopeId, accountId)
        member _.List scopeId = inner.List scopeId

        member _.SetStatus(scopeId, accountId, status, actor) =
            inner.SetStatus(scopeId, accountId, status, actor)

        member _.SetPermissions(scopeId, accountId, permissions, actor) =
            inner.SetPermissions(scopeId, accountId, permissions, actor)

        member _.MintToken request = inner.MintToken request
        member _.ListTokens(scopeId, accountId) = inner.ListTokens(scopeId, accountId)

        member _.RevokeToken(scopeId, tokenId, actor) =
            inner.RevokeToken(scopeId, tokenId, actor)

        member _.ValidateToken token = inner.ValidateToken token

/// What the host logs while it mounts the service-account stage over
/// `services`, in `mode`.
let private logOfStart mode (register: IServiceCollection -> unit) : string list =
    let builder = WebApplication.CreateBuilder()
    let logger = Logger.recording ()

    let config = {
        ServerConfig.defaults with
            Stores = {
                ServerConfig.defaults.Stores with
                    ServiceAccounts = mode
            }
    }

    builder.Services
        .AddSingleton<IBlobStorage>(InMemoryBlobStorage() :> IBlobStorage)
        .AddSingleton<IAuditLog>(NoOpAuditLog() :> IAuditLog)
        .AddSingleton<ILogger>(logger :> ILogger)
    |> ignore

    register builder.Services
    ComposeStores.registerServiceAccountStore builder.Services config
    use app = builder.Build()

    let stage =
        ConfigurePipeline.stages |> List.find (fun s -> s.Name = "ServiceAccountToken")

    Expect.isTrue (stage.When config) "the stage mounts"

    stage.Mount {
        App = app
        Config = config
        Logger = logger
        MetricsSink = Metrics.NoOpMetricsSink()
        Extensions = ComposeExtensions.empty
        Router = choose
        DevRoutes = []
    }

    logger.Lines |> List.map _.Message

let private unguardedStoreTests =
    testList "a store without the guarded writes" [
        for name, caller, declared, refusedOn in cases do
            testCaseAsync $"checks a mint and a re-enable before the act, on an account declaring {name}"
            <| async {
                let inner = freshStore ()
                let store = StoreWithoutGuardedWrites inner
                let! account = seed inner declared
                let api = apiAs store TeamRole.Admin caller
                let mint = api.MintToken(mintOn account.AccountId)
                let enable = api.SetAccountStatus(account.AccountId, ServiceAccountStatus.Active)

                match refusedOn with
                | None ->
                    let! minted = mint
                    expectOk "minted" minted |> ignore
                    let! _ = inner.SetStatus(teamId, account.AccountId, ServiceAccountStatus.Disabled, UserId "bob")
                    let! enabled = enable
                    Expect.equal (expectOk "enabled" enabled).Status ServiceAccountStatus.Active "re-enabled"
                | Some moduleName ->
                    do! expectRefused moduleName mint
                    do! expectRefused moduleName enable
            }

        for mode in [ EnabledServiceAccounts; CustomServiceAccountStore ] do
            testCase $"is named in the log, once, when the host starts under {mode}"
            <| fun _ ->
                let log =
                    logOfStart mode (fun services ->
                        services.AddSingleton<IServiceAccountStore>(StoreWithoutGuardedWrites(freshStore ()))
                        |> ignore)

                Expect.hasLength log 1 "one line"
                Expect.stringContains log[0] typeof<StoreWithoutGuardedWrites>.FullName "names the store"
                Expect.stringContains log[0] "does not implement IGuardedServiceAccountStore" "says what it lacks"

            testCase $"is not reported for a store that has them, under {mode}"
            <| fun _ ->
                let log =
                    logOfStart mode (fun services ->
                        services.AddSingleton<IServiceAccountStore>(freshStore ()) |> ignore)

                Expect.isEmpty log "nothing to say"

        testCase "is not reported for the built-in store"
        <| fun _ -> Expect.isEmpty (logOfStart EnabledServiceAccounts ignore) "nothing to say"

        testCase "is reported when it is registered per request"
        <| fun _ ->
            let log =
                logOfStart CustomServiceAccountStore (fun services ->
                    services.AddScoped<IServiceAccountStore>(fun _ -> StoreWithoutGuardedWrites(freshStore ()))
                    |> ignore)

            Expect.hasLength log 1 "one line"
            Expect.stringContains log[0] typeof<StoreWithoutGuardedWrites>.FullName "names the store"

        testCase "never stops the host: a store that cannot be built at start is a line in the log"
        <| fun _ ->
            let log =
                logOfStart CustomServiceAccountStore (fun services ->
                    services.AddSingleton<IServiceAccountStore>(fun _ -> failwith "directory offline")
                    |> ignore)

            Expect.hasLength log 1 "one line"
            Expect.stringContains log[0] "directory offline" "says why"

        testCase "never stops the host: a custom store nobody registered is a line in the log"
        <| fun _ -> Expect.hasLength (logOfStart CustomServiceAccountStore ignore) 1 "one line"
    ]

[<Tests>]
let tests =
    testList "ServiceAccountApiHandler — bounded by the caller's own permissions" [
        createTests
        updateTests
        mintTests
        enableTests
        orderTests
        statusTests
        interleavedTests
        unguardedStoreTests
    ]