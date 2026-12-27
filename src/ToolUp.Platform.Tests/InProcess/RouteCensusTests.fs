module ToolUp.Platform.Tests.InProcess.RouteCensusTests

open System
open System.IO
open System.Reflection
open System.Text.Json
open Expecto
open Microsoft.AspNetCore.TestHost
open Microsoft.FSharp.Reflection
open ToolUp.Platform
open ToolUp.Platform.Compose
open ToolUp.Platform.Scope.SurfaceEnforcement
open ToolUp.Platform.Tests.Contracts
open ToolUp.Platform.Tests.InProcess.GatedSsrHarness
open ToolUp.PublicRendering
open ToolUp.Remoting.Json.SystemTextJson

// ─── The route census: the full composition's authorization surface ───
//
// `AuthorizationSurface` derives what a composition exposes from what it
// registers. The composition baseline holds it over a two-module reference
// composition, which pins the mechanism. This holds it over everything forge
// itself registers, so a registration that appears without the baseline
// listing it fails here, in the same PR.
//
// What is generated, and from what:
//
//   * Remoting endpoints — every record of functions in a forge assembly this
//     pack loads that carries at least one sanctioned authorisation marker,
//     derived by `AuthorizationSurface.ofApiRecordType`. A served contract
//     must carry a marker on every method (the dispatcher refuses to start
//     otherwise), and an in-process record of functions carries none, so the
//     marker is what tells the two apart. Each is recorded under its
//     assembly's name as the component.
//   * Route requirements — the registry `SurfaceEnforcementMiddleware`
//     resolves against, built by the same expression the composition uses
//     (`fromServerConfig` merged with the resolved deployment's module
//     declarations), for a team deployment with share tokens and every forge
//     module that declares a route requirement composed. The SDK's built-in
//     entries and the module declarations are recorded as two components,
//     because the registry keeps no module of origin.
//   * In-handler gate declarations — the platform's and the Forms module's,
//     folded in by `resolveWithInHandlerGates`.
//
// Giraffe handlers are closures and are not enumerable, so the routes they
// serve are not here; `docs/platform/route-census.md` lists them, read from
// source. AI tools and event-triggered jobs are module registrations that
// need their companion's runtime dependencies to construct and are not HTTP
// routes; they are out of this census.
//
// ── Regeneration ──
//   $env:TOOLUP_APPROVE = "composition"
//   dotnet run --project src/ToolUp.Platform.Tests/ToolUp.Platform.Tests.fsproj -- --filter-test-list "route census"
//   Remove-Item Env:TOOLUP_APPROVE

let private jsonOptions =
    let o = FableConverters.create ()
    o.WriteIndented <- true
    o

let private baselinePath () =
    let assemblyDir = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location)

    let repoRoot =
        Path.GetFullPath(Path.Combine(assemblyDir, "..", "..", "..", "..", ".."))

    Path.Combine(repoRoot, "composition-baselines", "route-census-baseline.json")

/// The forge assemblies this pack loads: every `ToolUp.*` assembly beside the
/// test assembly that is not a test, proof or sample assembly.
let private forgeAssemblies () : Assembly list =
    Directory.GetFiles(AppContext.BaseDirectory, "ToolUp.*.dll")
    |> Array.map Path.GetFileNameWithoutExtension
    |> Array.filter (fun name -> not (name.Contains "Test" || name.Contains "Proofs" || name.Contains "Sample"))
    |> Array.sort
    |> Array.map (fun name -> Assembly.Load(AssemblyName name))
    |> List.ofArray

let private typesOf (assembly: Assembly) : Type array =
    try
        assembly.GetTypes()
    with :? ReflectionTypeLoadException as e ->
        e.Types |> Array.filter (isNull >> not)

let private isFunctionOrAsync (t: Type) =
    FSharpType.IsFunction t
    || (t.IsGenericType && t.GetGenericTypeDefinition() = typedefof<Async<unit>>)

let private allFields = BindingFlags.Public ||| BindingFlags.NonPublic

/// A remoting contract: an F# record whose every field is a function (or a
/// bare `Async`), at least one of which the dispatcher's classifier reads a
/// sanctioned authorisation marker from.
let private contractSurface (t: Type) : AuthorizationSurface option =
    if
        t.ContainsGenericParameters
        || not (FSharpType.IsRecord(t, allFields))
        || FSharpType.GetRecordFields(t, allFields).Length = 0
        || not (
            FSharpType.GetRecordFields(t, allFields)
            |> Array.forall (fun f -> isFunctionOrAsync f.PropertyType)
        )
    then
        None
    else
        let surface =
            AuthorizationSurface.ofApiRecordType (ComponentId.ofModule (t.Assembly.GetName().Name)) t

        if surface.Exposed |> List.exists (fun e -> e.Requires <> [ "unclassified" ]) then
            Some surface
        else
            None

/// Every remoting contract in the forge assemblies, with its surface.
let private contracts () : (Type * AuthorizationSurface) list =
    forgeAssemblies ()
    |> List.collect (fun assembly ->
        typesOf assembly
        |> Array.choose (fun t -> contractSurface t |> Option.map (fun s -> t, s))
        |> List.ofArray)

/// The census deployment: a team deployment with share tokens, with every forge
/// module that declares a route requirement composed.
let private censusApp () : ServerApp =
    ServerApp.empty
    |> ServerApp.withConfig {
        ServerConfig.defaults with
            Surfaces = Surfaces.teamWithShareTokens
    }
    |> ToolUp.Forms.FormsCompose.withForms (ToolUp.Forms.FormsCompose.FormsOptions.create ())
    |> ServerApp.resolve

/// One registry's entries as surface entries, through the module seam the
/// surface already reads: a prefix under its own default, and each exact
/// `(method, path)` as an override.
let private ofRegistry (component: string) (registry: SurfaceRequirementRegistry) : AuthorizationSurface =
    let prefixModules =
        registry.ModulePrefixes
        |> List.map (fun (prefix, requirement) ->
            ServerModule.create component
            |> ServerModule.withRoutePrefix prefix
            |> ServerModule.withDefaultSurfaceRequirement requirement)

    let exactModule =
        registry.Exact
        |> Map.fold
            (fun m (httpMethod, path) requirement ->
                ServerModule.withRouteSurfaceRequirement httpMethod path requirement m)
            (ServerModule.create component)

    AuthorizationSurface.ofModules (exactModule :: prefixModules)

/// The full composition's authorization surface.
let private censusSurface () : AuthorizationSurface =
    let app = censusApp ()

    let componentOf (t: Type) =
        ComponentId.ofModule (t.Assembly.GetName().Name)

    let sdkBuiltIn =
        SurfaceRequirementRegistry.fromServerConfig app.Config
        |> ofRegistry "_platform.sdk-built-in"

    let moduleDeclared =
        SurfaceRequirementRegistry.empty
        |> SurfaceRequirementRegistry.merge app.ModuleSurfaceDefaults app.RouteSurfaceOverrides
        |> ofRegistry "_platform.module-declared"

    let declarations =
        PlatformInHandlerGates.all (componentOf typeof<JobApi>)
        @ ToolUp.Forms.FormsInHandlerGates.formApi (componentOf typeof<ToolUp.Forms.FormApi.IFormApi>)

    AuthorizationSurface.mergeAll (sdkBuiltIn :: moduleDeclared :: (contracts () |> List.map snd))
    |> AuthorizationSurface.resolveWithInHandlerGates declarations

let private serialise (surface: AuthorizationSurface) : string =
    JsonSerializer.Serialize(AuthorizationSurface.toWire surface, jsonOptions).Replace("\r\n", "\n")

/// Why `committed` is not the census of `surface`, or `None` when it is. A
/// structural difference is rendered through `renderDelta`, which leads with
/// the severity, so an added registration is named, not just a JSON diff.
let private verdict (surface: AuthorizationSurface) (committed: string) : string option =
    let committed = committed.Replace("\r\n", "\n")
    let rendered = serialise surface

    if committed = rendered then
        None
    else
        let baseline =
            JsonSerializer.Deserialize<AuthorizationSurfaceWireEntry list>(committed, jsonOptions)
            |> AuthorizationSurface.ofWire

        let delta = AuthorizationSurface.diff baseline surface

        if AuthorizationSurface.isEmptyDelta delta then
            Some
                "The committed route-census-baseline.json is not what the renderer writes, but the structural diff is empty: regenerate it (TOOLUP_APPROVE=composition) and commit it in the same PR."
        else
            Some(
                sprintf
                    "The full composition's authorization surface moved against the route census:\n%s\n\nIf the change is intended, regenerate composition-baselines/route-census-baseline.json (TOOLUP_APPROVE=composition) and commit it in the same PR, and update docs/platform/route-census.md."
                    (AuthorizationSurface.renderDelta delta)
            )

let private kindCount (kind: ExposedSurfaceKind) (surface: AuthorizationSurface) =
    AuthorizationSurface.ofKind kind surface |> List.length

// ─── A route the census found with no gate ────────────────────────────
//
// `GET /<slug>?format=…` answers a page in another representation. It read
// the page context-free and served it whatever its audience or publish
// state; it now serves only a page anyone may read, and declines every
// other so the page handler answers it with its own audience gate.

let private exportPages =
    Map["open", mkPage "open" PageAudience.Public
        "members", mkPage "members" PageAudience.Authenticated

        "draft",
        {
            mkPage "draft" PageAudience.Public with
                Status = Draft
        }]

let private exportStatus (path: string) = async {
    let api = mkApi exportPages

    use! host =
        startHostWithApi api authenticatedSurface (ToolUp.Platform.Testing.Fakes.anonymousAuthProvider ()) ignore [
            NarrativeExportHandler.handler api
        ]

    use client = host.GetTestClient()
    return! sendMethod client Net.Http.HttpMethod.Get None path
}

[<Tests>]
let tests =
    testList "route census" [
        test "the full composition's surface matches the committed census baseline" {
            let surface = censusSurface ()
            let path = baselinePath ()

            if Approve.admit "composition" then
                File.WriteAllText(path, serialise surface)
            elif not (File.Exists path) then
                failtestf
                    "no committed route census at %s. Generate it with TOOLUP_APPROVE=composition and commit it."
                    path
            else
                match verdict surface (File.ReadAllText path) with
                | Some failure -> failtest failure
                | None -> ()
        }

        test "a registration the baseline does not list fails the census" {
            let surface = censusSurface ()

            let added =
                surface
                |> AuthorizationSurface.withSurface {
                    Component = ComponentId.ofModule "census-probe"
                    ExposedKind = ExposedRoute
                    Endpoint = "GET /api/census-probe/open"
                    Requires = [ "subject:AnonymousKind" ]
                    Access = AnonymousReachable
                }

            match verdict added (serialise surface) with
            | Some failure -> Expect.stringContains failure "census-probe" "the failure names the unlisted registration"
            | None -> failtest "an unlisted registration passed the census"
        }

        testCaseAsync "an export serves only a page anyone may read"
        <| async {
            let! openStatus, openBody = exportStatus "/open?format=html"
            Expect.equal openStatus 200 "a public page exports"
            Expect.stringContains openBody "body-open" "a public page exports its body"

            let! membersStatus, membersBody = exportStatus "/members?format=html"
            Expect.equal membersStatus 401 "an anonymous export of a members' page meets the audience gate"
            Expect.isFalse (membersBody.Contains "body-members") "a refused export carries no page body"

            let! draftStatus, draftBody = exportStatus "/draft?format=html"
            Expect.equal draftStatus 404 "a draft page exports to no one"
            Expect.isFalse (draftBody.Contains "body-draft") "a draft export carries no page body"
        }

        test "the census reaches every contract assembly and both route registries" {
            let surface = censusSurface ()

            let contractNames = contracts () |> List.map (fun (t, _) -> t.Name) |> Set.ofList

            for expected in
                [
                    "TeamApi"
                    "IFormApi"
                    "IPublicFormApi"
                    "ISchedulingApi"
                    "IMediaApi"
                    "IOfflineSyncApi"
                    "IAlgorithmCatalogApi"
                    "KnowledgeApi"
                    "AIAssistantApi"
                ] do
                Expect.isTrue (contractNames.Contains expected) (sprintf "the population rule finds %s" expected)

            Expect.isGreaterThanOrEqual
                (kindCount ExposedRemotingEndpoint surface)
                350
                "at least the 350 remoting methods of the last census"

            Expect.isNonEmpty
                (AuthorizationSurface.ofComponent (ComponentId.ofModule "_platform.module-declared") surface)
                "the module-declared registry is projected"

            Expect.isNonEmpty
                (AuthorizationSurface.ofComponent (ComponentId.ofModule "_platform.sdk-built-in") surface)
                "the SDK's built-in registry is projected"
        }
    ]