// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.Platform.Tests.WriteGateSubjectKindTests

open System
open System.Reflection
open Microsoft.AspNetCore.Http
open Microsoft.Extensions.DependencyInjection
open Expecto
open ToolUp.Platform
open ToolUp.Platform.Config
open ToolUp.Platform.Config.TeamManagement
open ToolUp.Platform.Infra
open ToolUp.Platform.Jobs
open ToolUp.Platform.Scope
open ToolUp.Platform.Testing

// ─── A write gate states its verdict for every subject kind ─────────
//
// Every hand-written Owner/Admin write gate goes through
// `WriteGate.require`. These tests drive each handler's own write path
// once per subject kind, so a handler that stops calling the gate, or a
// gate that admits a kind by falling through, turns a case red:
//
//   * an Owner or Admin of the team writes; a Member is refused;
//   * a signed-in user writes to its personal scope;
//   * a service account writes only where it declares `Write`;
//   * a share-link claim bearer is refused;
//   * a publication reader is refused;
//   * an anonymous session is not refused by the gate (it holds no
//     persistent scope, so most handlers refuse it at scope resolution).

// ─── Stores that say "the gate let this through" ─────────────────────

/// The text every stub store member's exception carries: reaching one
/// means the write passed the gate.
[<Literal>]
let private GatePassedMarker = "write gate passed"

/// Raised by every stub store member.
type GatePassedException(memberName: string) =
    inherit Exception(GatePassedMarker + ": " + memberName)

/// A `DispatchProxy` whose every member raises `GatePassedException`.
type PassedProxy() =
    inherit DispatchProxy()

    override _.Invoke(targetMethod: MethodInfo, _: obj array) : obj =
        raise (GatePassedException targetMethod.Name)

let private passedStub<'T> () : 'T = DispatchProxy.Create<'T, PassedProxy>()

// ─── The callers ─────────────────────────────────────────────────────

let private teamId = "team-gate"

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

let private claim (resourceKind: string) : ShareTokenClaim = {
    TokenId = "token-1"
    ScopeId = "scope-claim"
    ResourceKind = resourceKind
    ResourceId = "resource-1"
    AttributedHandle = Some "holder"
    IssuedBy = "issuer"
    IssuedAt = DateTimeOffset.UtcNow
    ExpiresAt = DateTimeOffset.UtcNow.AddDays 1.0
    UseLimit = None
    UsedCount = 0
    Revoked = false
    RateLimit = None
}

/// The context `subject` holds `permissions` in, with the storage scope
/// scope resolution derives for it.
let private contextFor (permissions: ModulePermissions) (subject: Subject) : AccessContext =
    let access = AccessContext.ofSubject permissions subject

    {
        access with
            StorageScope = AccessContext.configScope access
    }

/// One caller of a write path: who it is, the team role the team store
/// answers for it, and what the gate must do with it.
type private Caller = {
    Name: string
    Access: string -> AccessContext
    Role: TeamRole
    Expect: Expectation
}

and private Expectation =
    /// The handler writes (or reaches its store).
    | Writes
    /// The gate refuses, and a handler that renders the reason renders
    /// one containing this text.
    | RefusedSaying of string
    /// Refused, by the gate or by the scope the subject lacks.
    | Refused
    /// Never refused by the gate; the handler's scope rule decides.
    | NotRefusedByTheGate

let private callers: Caller list = [
    {
        Name = "a team Owner"
        Access = fun _ -> contextFor ModulePermissions.Unrestricted (TeamMember("owner", teamId))
        Role = TeamRole.Owner
        Expect = Writes
    }
    {
        Name = "a team Admin"
        Access = fun _ -> contextFor ModulePermissions.Unrestricted (TeamMember("admin", teamId))
        Role = TeamRole.Admin
        Expect = Writes
    }
    {
        Name = "a team Member"
        Access = fun _ -> contextFor ModulePermissions.Unrestricted (TeamMember("member", teamId))
        Role = TeamRole.Member
        Expect = RefusedSaying "Your role: Member"
    }
    {
        Name = "a signed-in user in its personal scope"
        Access = fun _ -> contextFor ModulePermissions.Unrestricted (AuthenticatedUser "solo")
        Role = TeamRole.Member
        Expect = Writes
    }
    {
        Name = "a service account that declares Write on the surface"
        Access =
            fun surface ->
                contextFor
                    (ModulePermissions.Restricted(Map.ofList [ surface, [ ModulePermission.Write ] ]))
                    (ClaimBearer(claim ServiceAccountTypes.ClaimResourceKind))
        Role = TeamRole.Member
        Expect = Writes
    }
    {
        Name = "a service account that declares only Read on the surface"
        Access =
            fun surface ->
                contextFor
                    (ModulePermissions.Restricted(Map.ofList [ surface, [ ModulePermission.Read ] ]))
                    (ClaimBearer(claim ServiceAccountTypes.ClaimResourceKind))
        Role = TeamRole.Member
        Expect = RefusedSaying "does not declare Write"
    }
    {
        Name = "a service account without the permission"
        Access =
            fun _ ->
                contextFor
                    (ModulePermissions.Restricted(Map.ofList [ "some-other-module", [ ModulePermission.Admin ] ]))
                    (ClaimBearer(claim ServiceAccountTypes.ClaimResourceKind))
        Role = TeamRole.Member
        Expect = RefusedSaying "does not declare Write"
    }
    {
        Name = "a share-link claim bearer"
        Access = fun _ -> contextFor ModulePermissions.Unrestricted (ClaimBearer(claim "form"))
        Role = TeamRole.Owner
        Expect = RefusedSaying "shared-link credential"
    }
    {
        Name = "a publication reader"
        Access = fun _ -> contextFor ModulePermissions.Unrestricted (PublicationReader "reader")
        Role = TeamRole.Owner
        Expect = Refused
    }
    {
        Name = "an anonymous session"
        Access = fun _ -> contextFor ModulePermissions.Unrestricted (AnonymousSession "session-1")
        Role = TeamRole.Owner
        Expect = NotRefusedByTheGate
    }
]

/// Text only a gate refusal carries.
let private gateFragments = [
    "Only team owners and admins"
    "You are not a member of this team"
    "does not declare Write"
    "shared-link credential"
    "publication reader cannot"
]

// ─── Driving a handler ───────────────────────────────────────────────

type private Outcome =
    | Wrote
    | Refusal of string

/// Run one write and read its outcome: a stub store reached, or `Ok`, is a
/// write; an `Error` is a refusal rendered by `render`.
let private outcomeOf (render: 'e -> string) (work: unit -> Async<Result<'a, 'e>>) : Outcome =
    try
        match Async.RunSynchronously(work ()) with
        | Ok _ -> Wrote
        | Error e ->
            let text = render e

            if text.Contains GatePassedMarker then
                Wrote
            else
                Refusal text
    with ex when (string ex).Contains GatePassedMarker ->
        Wrote

/// A request carrying `access` and a team store answering `role`, with
/// `configure` adding the handler's own services.
let private requestFor (access: AccessContext) (role: TeamRole) (configure: IServiceCollection -> unit) : HttpContext =
    let services = ServiceCollection()
    services.AddSingleton<AccessContext>(access) |> ignore
    services.AddSingleton<ITeamStore>(teamStoreWith role) |> ignore
    configure services
    let ctx = DefaultHttpContext() :> HttpContext
    ctx.RequestServices <- services.BuildServiceProvider()
    AccessContext.stamp ctx.Items access
    ctx

/// One handler's write path, driven for a caller.
type private Handler = {
    Name: string
    Surface: string
    /// Whether the handler's refusal carries the gate's reason text.
    RendersReason: bool
    /// Whether the handler's scope resolver gives a claim bearer a scope.
    /// Where it does not, a service account the gate admits is refused
    /// by the scope rule instead, never by the gate.
    ClaimBearersHaveScope: bool
    Write: AccessContext -> TeamRole -> Outcome
}

let private noServices (_: IServiceCollection) = ()

let private handlers: Handler list = [
    {
        Name = "ConfigHandler.SaveModuleConfig"
        Surface = WriteGate.Surface.Configuration
        RendersReason = true
        ClaimBearersHaveScope = true
        Write =
            fun access role ->
                let ctx =
                    requestFor access role (fun s ->
                        s.AddSingleton<IConfigStore>(passedStub<IConfigStore> ()) |> ignore)

                let api = ConfigHandler.configApi [] ctx
                // No entry is registered, so a caller past the gate is told
                // the key is unknown.
                outcomeOf
                    (fun (e: string) ->
                        if e.StartsWith "Unknown module config key" then
                            GatePassedMarker
                        else
                            e)
                    (fun () -> api.SaveModuleConfig("module", Map.empty))
    }
    {
        Name = "UserSchemaApiHandler.DeleteSchema"
        Surface = WriteGate.Surface.UserSchemas
        RendersReason = true
        ClaimBearersHaveScope = true
        Write =
            fun access role ->
                let ctx =
                    requestFor access role (fun s ->
                        s.AddSingleton<IUserSchemaStore>(passedStub<IUserSchemaStore> ()) |> ignore)

                let api = UserSchemaApiHandler.userSchemaApi ctx
                outcomeOf (sprintf "%A") (fun () -> api.DeleteSchema "schema-1")
    }
    {
        Name = "FeatureFlagHandler.ClearOverride"
        Surface = WriteGate.Surface.FeatureFlags
        RendersReason = true
        ClaimBearersHaveScope = false
        Write =
            fun access role ->
                let ctx =
                    requestFor access role (fun s ->
                        let store = passedStub<IFeatureFlagStore> ()
                        s.AddSingleton<IFeatureFlagStore>(store) |> ignore

                        s.AddSingleton<FlagEvaluator.FlagEvaluator>(FlagEvaluator.create store [] None)
                        |> ignore)

                let api = FeatureFlagHandler.featureFlagApi [] ctx
                // No flag is declared, so a caller past the gate is told the
                // flag is unknown.
                outcomeOf
                    (fun (e: string) ->
                        if e.StartsWith "Unknown feature flag" then
                            GatePassedMarker
                        else
                            e)
                    (fun () -> api.ClearOverride "flag")
    }
    {
        Name = "MaintenanceApiHandler.RebuildEventIndexes"
        Surface = WriteGate.Surface.Maintenance
        RendersReason = true
        ClaimBearersHaveScope = true
        Write =
            fun access role ->
                let ctx = requestFor access role noServices

                let api =
                    MaintenanceApiHandler.maintenanceApi
                        (fun () -> Some(fun _ -> async { return 0 }))
                        (fun () -> None)
                        ctx

                outcomeOf id (fun () -> api.RebuildEventIndexes())
    }
    {
        Name = "MigrationApiHandler.TriggerMigration"
        Surface = WriteGate.Surface.DataMigrations
        RendersReason = true
        ClaimBearersHaveScope = true
        Write =
            fun access role ->
                let dataType: ToolUp.Platform.FileProcessor.DataType = {
                    Info = {
                        Id = "orders"
                        DisplayName = "orders"
                        Schema = None
                    }
                    Id = "orders"
                    SchemaVersion = 1
                    Migrations = []
                    Detect = fun _ -> async { return false }
                    Process = fun _ -> async { return failwith "never processed" }
                }

                let registry = MigrationRegistry([ dataType ], [])

                let runner =
                    MigrationRunner(
                        registry,
                        passedStub<IMigrationStatusStore> (),
                        passedStub<IDataObjectStore> (),
                        passedStub<IEventStore> (),
                        Logger.silent
                    )

                let ctx =
                    requestFor access role (fun s ->
                        s.AddSingleton<MigrationRegistry>(registry) |> ignore
                        s.AddSingleton<MigrationRunner>(runner) |> ignore)

                let api = MigrationApiHandler.dataMigrationApi ctx
                outcomeOf id (fun () -> api.TriggerMigration "orders")
    }
    {
        Name = "ModuleVisibilityApiHandler.ClearProfile"
        Surface = WriteGate.Surface.ModuleVisibility
        RendersReason = true
        ClaimBearersHaveScope = false
        Write =
            fun access role ->
                let ctx =
                    requestFor access role (fun s ->
                        s.AddSingleton<IModuleVisibilityStore>(passedStub<IModuleVisibilityStore> ())
                        |> ignore)

                let api = ModuleVisibilityApiHandler.moduleVisibilityApi [] ctx
                outcomeOf id (fun () -> api.ClearProfile())
    }
    {
        Name = "JobApiHandler.Schedule"
        Surface = WriteGate.Surface.Jobs
        RendersReason = true
        ClaimBearersHaveScope = true
        Write =
            fun access role ->
                let ctx =
                    requestFor access role (fun s ->
                        s.AddSingleton<IJobScheduler>(passedStub<IJobScheduler> ()) |> ignore)

                let api = JobApiHandler.jobApi ctx

                let registration: JobRegistration = {
                    ScopeId = "ignored"
                    Handler = "undeclared.handler"
                    Payload = ""
                    Trigger = Manual
                    Idempotency = None
                    RetryPolicy = JobRetryPolicy.defaults
                    ShardKey = None
                    Precision = Minute
                    CreatedBy = "ignored"
                    Tags = Map.empty
                }

                // No handler is declared wire-schedulable, so a caller past
                // the gate is told the handler is not registered.
                outcomeOf
                    (fun e ->
                        match e with
                        | ScheduleError.HandlerNotRegistered _ -> GatePassedMarker
                        | ScheduleError.StorageFailure msg -> msg
                        | other -> sprintf "%A" other)
                    (fun () -> api.Schedule registration)
    }
    {
        Name = "DataIngestionApiHandler.DeleteDataSource"
        Surface = WriteGate.Surface.DataSources
        RendersReason = true
        ClaimBearersHaveScope = true
        Write =
            fun access role ->
                let ctx =
                    requestFor access role (fun s ->
                        s.AddSingleton<IDataSourceConfigStore>(passedStub<IDataSourceConfigStore> ())
                        |> ignore)

                let api = DataIngestionApiHandler.dataIngestionApi ctx
                outcomeOf id (fun () -> api.DeleteDataSource "source-1")
    }
    {
        Name = "ModelExecutionApiHandler.SubmitFitBatch"
        Surface = WriteGate.Surface.ModelExecution
        RendersReason = true
        ClaimBearersHaveScope = true
        Write =
            fun access role ->
                let ctx = requestFor access role noServices
                let api = ModelExecutionApiHandler.modelExecutionApi ctx
                // No scheduler is composed, so a caller past the gate is told
                // the substrate is disabled.
                outcomeOf
                    (fun e ->
                        match e with
                        | ModelExecutionRefusal.SubstrateDisabled _ -> GatePassedMarker
                        | ModelExecutionRefusal.Forbidden msg -> msg
                        | other -> sprintf "%A" other)
                    (fun () -> api.SubmitFitBatch { BatchId = "batch-1"; Items = [] })
    }
    {
        Name = "FormApiHandler.DeleteSchema"
        Surface = ToolUp.Forms.FormApiHandler.WriteSurface
        RendersReason = false
        ClaimBearersHaveScope = true
        Write =
            fun access role ->
                let ctx = requestFor access role noServices

                let api =
                    ToolUp.Forms.FormApiHandler.formApi
                        (passedStub<ToolUp.Forms.IFormStore.IFormStore> ())
                        (passedStub<ToolUp.Forms.IWorkflowEngine.IWorkflowEngine> ())
                        ToolUp.Forms.FormValidator.emptyRegistry
                        (passedStub<IAuditLog> ())
                        Map.empty
                        None
                        None
                        None
                        None
                        ToolUp.Forms.AnalyserCache.noOpCache
                        []
                        None
                        ctx

                outcomeOf (sprintf "%A") (fun () -> api.DeleteSchema "form-1")
    }
    {
        Name = "AISettingsHandler.DeleteInstance"
        Surface = ToolUp.AI.AISettingsHandler.WriteSurface
        RendersReason = true
        ClaimBearersHaveScope = true
        Write =
            fun access role ->
                let ctx =
                    requestFor access role (fun s ->
                        s.AddSingleton<ToolUp.Platform.Secrets.ISecretStore>(
                            passedStub<ToolUp.Platform.Secrets.ISecretStore> ()
                        )
                        |> ignore)

                let api =
                    ToolUp.AI.AISettingsHandler.aiSettingsApi
                        (passedStub<ToolUp.AI.IAIProviderFactory> ())
                        (passedStub<ToolUp.Platform.Providers.IProviderProfile> ())
                        ctx

                outcomeOf id (fun () -> api.DeleteInstance "instance-1")
    }
]

// ─── The verdict table ───────────────────────────────────────────────

let private check (handler: Handler) (caller: Caller) =
    let access = caller.Access handler.Surface
    let outcome = handler.Write access caller.Role

    let expected =
        match caller.Expect, access.Subject with
        | Writes, ClaimBearer _ when not handler.ClaimBearersHaveScope -> NotRefusedByTheGate
        | expectation, _ -> expectation

    match expected, outcome with
    | Writes, Wrote -> ()
    | Writes, Refusal text -> failtest $"{handler.Name}: {caller.Name} should write, and was refused: {text}"
    | RefusedSaying _, Wrote
    | Refused, Wrote -> failtest $"{handler.Name}: {caller.Name} should be refused, and wrote"
    | RefusedSaying expected, Refusal text ->
        if handler.RendersReason then
            Expect.stringContains text expected $"{handler.Name}: {caller.Name} is refused for the stated reason"
    | Refused, Refusal _ -> ()
    | NotRefusedByTheGate, Wrote -> ()
    | NotRefusedByTheGate, Refusal text ->
        let byTheGate = gateFragments |> List.exists text.Contains
        Expect.isFalse byTheGate $"{handler.Name}: {caller.Name} is not refused by the write gate (got: {text})"

let private gateTests =
    testList "WriteGate.require" [
        testCase "a team member whose deployment composes no team store is refused" (fun () ->
            let access = contextFor ModulePermissions.Unrestricted (TeamMember("admin", teamId))

            let verdict =
                WriteGate.require None WriteGate.Surface.Configuration access
                |> Async.RunSynchronously

            Expect.equal verdict (Error WriteGate.Refusal.TeamsUnavailable) "no team store, no role to read")

        testCase
            "a platform administrator who is a team Member is refused: the platform role confers nothing"
            (fun () ->
                let access = {
                    contextFor ModulePermissions.Unrestricted (TeamMember("member", teamId)) with
                        PlatformRole = Some PlatformRole.PlatformAdmin
                }

                let verdict =
                    WriteGate.require (Some(teamStoreWith TeamRole.Member)) WriteGate.Surface.Configuration access
                    |> Async.RunSynchronously

                Expect.equal verdict (Error(WriteGate.Refusal.InsufficientRole TeamRole.Member)) "membership decides")

        testCase "a service account holding Admin on the surface writes (Admin implies Write)" (fun () ->
            let access =
                contextFor
                    (ModulePermissions.Restricted(Map.ofList [ WriteGate.Surface.Jobs, [ ModulePermission.Admin ] ]))
                    (ClaimBearer(claim ServiceAccountTypes.ClaimResourceKind))

            let verdict =
                WriteGate.require None WriteGate.Surface.Jobs access |> Async.RunSynchronously

            Expect.equal verdict (Ok()) "Admin implies Write")

        testCase "a share-link bearer holding unrestricted module permissions is still refused" (fun () ->
            let access = contextFor ModulePermissions.Unrestricted (ClaimBearer(claim "form"))

            let verdict =
                WriteGate.require None WriteGate.Surface.Jobs access |> Async.RunSynchronously

            Expect.equal verdict (Error WriteGate.Refusal.ClaimBearer) "only a service-account claim can declare")
    ]


let tests =
    testList "forge#1284 write gate per subject kind" [
        gateTests
        testList "handlers" [
            for handler in handlers do
                testList handler.Name [
                    for caller in callers do
                        testCase caller.Name (fun () -> check handler caller)
                ]
        ]
    ]