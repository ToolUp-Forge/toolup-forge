module ToolUp.Platform.Tests.Composition.CompositionBaselineTests

open System
open ToolUp.Platform.Tests.Contracts
open System.IO
open System.Reflection
open System.Text.Json
open Expecto
open Microsoft.AspNetCore.Http
open ToolUp.Platform
open ToolUp.Platform.FileProcessor
open ToolUp.Remoting.Json.SystemTextJson
open ToolUp.Platform.Config
open ToolUp.Platform.Jobs
open ToolUp.Platform.Audit
open ToolUp.Platform.Compose
open ToolUp.Platform.Testing

// ─── The composition golden-file CI gate ──────────────────────────────
//
// Mirrors the public-API baseline guard for the *composed surface*: build a
// reference composition's `CompositionManifest`, serialise it to a checked-in
// `composition-baselines/composition-baseline.json` golden file, and fail CI
// when a PR silently drops a module / companion, swaps an impl, or changes a
// datatype — until the change is acknowledged by regenerating the baseline.
//
// ── Additive-vs-acknowledged policy (the human checkpoint) ──
// The gate holds the committed baseline to exactly what the renderer writes
// today. A structural change — a module / companion / datatype / tool added,
// removed, or changed, or a config knob value moved — fails with the readable
// `CompositionDiff` delta; any other difference (a schema step, a recorded
// field the diff does not cover) fails as a stale baseline. Accepting the
// change is a deliberate, reviewed edit of the golden file in the SAME PR
// (regenerate with the switch below), so the composition change is visible
// in review.
//
// ── Machine independence ──
// The reference composition states no configuration of its own, so its
// seal-relevant config keys render from their typed defaults, never from the
// process environment, an installed manifest or a selected profile: the
// approval writes the same file on every machine.
//
// ── Regeneration path ──
//   $env:TOOLUP_APPROVE = "composition"
//   dotnet run --project src/ToolUp.Platform.Tests/ToolUp.Platform.Tests.fsproj -- --filter-test-list CompositionBaseline
//   Remove-Item Env:TOOLUP_APPROVE
//
// This is test-tier + repo-baseline only — zero shipped code, a consumer
// deployment is byte-for-byte unchanged (GP 11 / GP 13). Wired into
// `VerifyAll` by virtue of living in the Platform test pack.

// Indented, byte-stable JSON so the committed golden file is human-diffable
// in review. `create ()` returns a fresh options instance, so setting
// WriteIndented before first use is safe.
let private jsonOptions =
    let o = FableConverters.create ()
    o.WriteIndented <- true
    o

/// Repo root (toolup-forge) derived from the running test assembly, the same
/// way the public-API guard derives it: bin/<Config>/net10.0/…Tests.dll → up 5.
let private repoRoot () =
    let assemblyDir = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location)
    Path.GetFullPath(Path.Combine(assemblyDir, "..", "..", "..", "..", ".."))

/// `toolup-forge/composition-baselines/composition-baseline.json` — the
/// committed golden file.
let private baselinePath () =
    Path.Combine(repoRoot (), "composition-baselines", "composition-baseline.json")

/// The event-topology half of the same gate, in its own
/// golden file beside the manifest one. A separate file rather than a
/// field grown onto `CompositionManifest`: growing a shipped F# record
/// breaks its constructor (the reason recorded on `SlotRequirementSet`
/// and `ClassifiedCompositionRule`), and the two baselines join on the
/// `ComponentId`s they both key against. Both are approved by the same
/// `TOOLUP_APPROVE_COMPOSITION` flag, so accepting a composition change
/// accepts its topology consequence in the same act.
let private topologyBaselinePath () =
    Path.Combine(repoRoot (), "composition-baselines", "event-topology-baseline.json")

/// The data-footprint half of the same gate, in its own golden
/// file beside the other two, for the same reason: a sidecar keyed by
/// `ComponentId` rather than a field grown onto a shipped record. This is
/// the baseline that makes "a component started persisting personal data" a
/// reviewable change rather than a silent one — the delta renders the class
/// with its `PII` marker, so the failure says what moved.
let private footprintBaselinePath () =
    Path.Combine(repoRoot (), "composition-baselines", "data-footprint-baseline.json")

/// The authorization-surface half of the same gate, in its own
/// golden file beside the other three, for the same sidecar reason. This is
/// the baseline that makes "an endpoint became reachable without
/// authentication" or "a requirement was weakened" a CI failure rather than
/// a pentest finding — the delta leads with its severity, so the failure
/// says not just what moved but how loudly.
let private authorizationBaselinePath () =
    Path.Combine(repoRoot (), "composition-baselines", "authorization-surface-baseline.json")

// There is deliberately NO seam-authority baseline here. Its
// `SeamAuthoritySurface` is derived from a composed `SeamGrantSignature`,
// which — exactly like `ScaleDeclarations` — is
// composition-call-site data with no `ServerApp` field to read it from,
// so the reference composition declares no grants and never can until a
// later phase gives it somewhere to declare them. A golden file over an
// input nothing can reach is a gate that cannot fail, which is worse
// than no gate: it reads as coverage. The projection, its diff, its
// severity and its wire round-trip are pinned in
// `InProcess/SeamAuthorityTests.fs`, and the consumer-side golden file
// is the five lines in `docs/migrations/688-seam-authority-grants.md`.

/// The rule-manifest half of the same gate. Unlike the other
/// four this one is not derived from the reference *composition* at all:
/// it pins the **prover**, not the proven. A rule added, removed,
/// tightened (a minor bump), or reworded (a patch bump) changes what
/// every consumer's preflight means, and before this file that change
/// was invisible in review — the composition baseline is identical
/// whether the rules moved or not. Pinning it here makes a rules-only
/// change a reviewed diff, which is also what enforces the bump
/// discipline: the version string sits beside the description it
/// governs, so a message edit with no patch bump is visible in the same
/// hunk.
let private ruleManifestBaselinePath () =
    Path.Combine(repoRoot (), "composition-baselines", "rule-manifest-baseline.json")

/// Regeneration path: `TOOLUP_APPROVE=composition` rewrites the baselines
/// instead of comparing.
let private approveModeOn () = Approve.admit "composition"

// ── The reference composition (mirrors CompositionManifestTests' stubs) ──

// A minimal `DataType` whose `Detect` / `Process` are never invoked — the
// manifest reads its `Id` only.
let private stubDataType (id: string) : DataType = {
    Info = {
        Id = id
        DisplayName = id
        Schema = None
    }
    Id = id
    SchemaVersion = DataTypes.initialSchemaVersion
    Migrations = []
    Detect = fun _ -> async { return false }
    Process = fun _ -> async { return failwith "stub DataType.Process is never called by the manifest projector" }
}

let private stubTool
    (name: string)
    (emits: ActionDeclaration list option)
    : AIToolDefinition * (HttpContext -> string -> Async<string>) =
    {
        Name = name
        Description = ""
        Parameters = []
        SourceModule = "baseline-reference"
        EmitsActions = emits
        Location = ServerResident
        Surface = Both
        IsLiveInterface = false
        ResultBudget = DefaultResultBudget
        Effects = UndeclaredEffects
    },
    (fun _ _ -> async { return "" })

/// A job handler that is never dispatched — the topology derivation reads
/// the declaration's `Trigger`, never the handler.
type private StubJobHandler() =
    interface IJobHandler with
        member _.Execute(_) = async { return JobResult.Success }

/// The reference composition's modules — a couple of them (explicit
/// stable ids), a datatype + an action-emitting tool on the first, and an
/// `OnEvent` subscription on the second. Representative enough that an
/// accidental drop / swap / datatype change (or a severed messaging edge)
/// in forge's compose surface is caught, small enough to stay stable
/// across unrelated changes. Editing it is a deliberate act that
/// regenerates both baselines.
///
/// The job declaration and the tool's `EmitsActions` are read by the
/// topology gate and by nothing in the manifest — the
/// manifest enumerates modules / companions / datatypes / tools, so the
/// composition baseline is unaffected by them. The route
/// declarations are the same story for the authorization gate:
/// a route prefix under the strict default and one deliberately public
/// endpoint, so the baseline carries at least one entry of each
/// classification — including the anonymous-reachable headline class.
let private referenceModules () : ServerModule list =
    let orders =
        ServerModule.create "Orders"
        |> ServerModule.withComponentId "orders-service"
        |> ServerModule.withDataTypes [ stubDataType "SalesData" ]
        |> ServerModule.withRoutePrefix "/api/orders/"
        |> ServerModule.withAITools [
            stubTool
                "orders.run"
                (Some [
                    {
                        ModuleId = "Inventory"
                        ActionKey = "reserve-stock"
                        Description = ""
                        PayloadSchema = None
                    }
                ])
        ]

    let inventory =
        ServerModule.create "Inventory"
        |> ServerModule.withComponentId "inventory-service"
        |> ServerModule.withDataTypes [ stubDataType "StockData" ]
        |> ServerModule.withRoutePrefix "/api/inventory/"
        |> ServerModule.withRouteSurfaceRequirement "GET" "/api/inventory/public/stock" SurfaceRequirement.public_
        |> ServerModule.withJobHandler ("inventory.on-order", StubJobHandler(), OnEvent "OrderPlaced")

    [ orders; inventory ]

let private referenceApp () : ServerApp =
    ServerApp.empty
    |> ServerApp.addModules (referenceModules ())
    |> ServerApp.withAuditSink (InMemoryAuditSink "primary-archive")

/// The reference composition's own configuration: it states none, so every
/// key resolves as unset and seals as its typed default.
let private referenceConfiguration (_: string) : string option = None

/// The reference manifest with its sealed config keys rendered from
/// `referenceConfiguration`. `ServerApp.compositionManifest` reads the keys
/// through the ambient resolution seam, so the key SET is kept from it and
/// only each key's value is re-rendered: a key joining or leaving the seal
/// still moves the baseline, a machine's environment never does.
let private referenceManifest () : CompositionManifest =
    let manifest = ServerApp.compositionManifest (referenceApp ())

    let fixedKeys =
        CompositionManifest.sealedConfigKeys manifest
        |> List.map (fun recorded ->
            ConfigKeys.keys
            |> List.tryFind (fun key -> key.EnvVar = recorded.Name)
            |> Option.bind (fun key -> ConfigKeys.ConfigKeySeal.render key (referenceConfiguration key.EnvVar))
            |> Option.map (CompositionManifest.knob recorded.Name)
            |> Option.defaultWith (fun () ->
                failwithf "sealed config key %s is not a registered seal-relevant key" recorded.Name))

    manifest |> CompositionManifest.withConfigKeys fixedKeys

let private serialise (m: CompositionManifest) : string =
    JsonSerializer.Serialize(m, jsonOptions).Replace("\r\n", "\n")

/// The reference composition's derived event topology. Same
/// modules, second lens.
let private referenceTopology () : EventTopology =
    EventTopology.ofModules (referenceModules ())

/// The topology persisted through its plain-string wire projection, so the
/// golden file never depends on the `Set` / single-case-union shapes
/// round-tripping through a serialiser.
let private serialiseTopology (topology: EventTopology) : string =
    JsonSerializer.Serialize(EventTopology.toWire topology, jsonOptions).Replace("\r\n", "\n")

/// The reference composition's derived data footprint. Same
/// modules + audit sink, third lens: what each component leaves at rest and
/// behind which store seam.
let private referenceFootprint () : FootprintSignature =
    DataFootprintDerivation.ofApp (referenceApp ())

/// The footprint persisted through its plain-string wire projection, so the
/// golden file never depends on the `Set` / union shapes round-tripping
/// through a serialiser.
let private serialiseFootprint (signature: FootprintSignature) : string =
    JsonSerializer.Serialize(DataFootprint.toWire signature, jsonOptions).Replace("\r\n", "\n")

/// The reference composition's derived authorization surface.
/// Same modules, fourth lens: what each component exposes, and what each
/// exposed entry requires.
let private referenceAuthorizationSurface () : AuthorizationSurface =
    AuthorizationSurface.ofModules (referenceModules ())

/// The surface persisted through its plain-string wire projection, so the
/// golden file never depends on the union shapes round-tripping through a
/// serialiser.
let private serialiseAuthorizationSurface (surface: AuthorizationSurface) : string =
    JsonSerializer.Serialize(AuthorizationSurface.toWire surface, jsonOptions).Replace("\r\n", "\n")

/// The shipped rule manifest with versions, as its published
/// wire document. Composition-independent: this is the prover, so the
/// reference app does not enter into it.
let private ruleManifestDocument () : RuleManifestWireDocument =
    CompositionRuleVersions.toWireDocument CompositionRuleVersions.allRules

let private serialiseRuleManifest (document: RuleManifestWireDocument) : string =
    JsonSerializer.Serialize(document, jsonOptions).Replace("\r\n", "\n")

/// A readable delta between two rule manifests: added / removed rules,
/// and — the case this gate exists for — a rule whose version moved,
/// with the bump classified so the reviewer reads "tightened", not
/// "1.0.0 became 1.1.0".
let private renderRuleManifestDelta (baseline: RuleManifestWireDocument) (current: RuleManifestWireDocument) : string =
    let byRule (doc: RuleManifestWireDocument) =
        doc.Rules |> List.map (fun r -> r.Rule, r) |> Map.ofList

    let before, after = byRule baseline, byRule current

    let added =
        current.Rules
        |> List.filter (fun r -> not (before.ContainsKey r.Rule))
        |> List.map (fun r -> sprintf "  + rule '%s' (%s) added at version %s" r.Rule r.Family r.Version)

    let removed =
        baseline.Rules
        |> List.filter (fun r -> not (after.ContainsKey r.Rule))
        |> List.map (fun r -> sprintf "  - rule '%s' (%s) removed (was version %s)" r.Rule r.Family r.Version)

    let describeBump (fromVersion: string) (toVersion: string) =
        match RuleVersion.tryParse fromVersion, RuleVersion.tryParse toVersion with
        | Some a, Some b ->
            match RuleVersion.bumpBetween a b with
            | Some PatchBump -> "patch — message / implementation only, prior conclusions stand"
            | Some MinorBump -> "MINOR — the rule TIGHTENED; prior passes are no longer evidence"
            | Some MajorBump -> "MAJOR — the rule's meaning changed; prior conclusions do not carry over"
            | None -> "not a forward bump"
        | _ -> "unparseable version"

    let changed =
        current.Rules
        |> List.choose (fun r ->
            match before.TryFind r.Rule with
            | Some prior when prior.Version <> r.Version ->
                Some(
                    sprintf
                        "  ~ rule '%s' version %s -> %s (%s)"
                        r.Rule
                        prior.Version
                        r.Version
                        (describeBump prior.Version r.Version)
                )
            | Some prior when prior.RuleDescription <> r.RuleDescription ->
                Some(
                    sprintf
                        "  ~ rule '%s' description changed with NO version bump (a message change is a patch bump) at version %s"
                        r.Rule
                        r.Version
                )
            | Some prior when prior.Severity <> r.Severity ->
                Some(sprintf "  ~ rule '%s' severity %s -> %s" r.Rule prior.Severity r.Severity)
            | _ -> None)

    let manifestVersionLine =
        if baseline.ManifestVersion <> current.ManifestVersion then
            [
                sprintf "  ~ manifest version %s -> %s" baseline.ManifestVersion current.ManifestVersion
            ]
        else
            []

    manifestVersionLine @ added @ removed @ changed |> String.concat "\n"

// ── The gate ──

/// Why a committed golden file is not what its renderer writes, or `None`
/// when it is. The committed text must equal the render: `structural` reads
/// the committed text and reports a difference the gate's own diff sees,
/// and any other difference (a schema step, a recorded field the diff does
/// not cover, a re-rendered layout) is a stale baseline naming its first
/// differing line. Line endings are not a difference.
let private textVerdict (file: string) (structural: string -> string option) (committed: string) (rendered: string) =
    let committed = committed.Replace("\r\n", "\n")

    if committed = rendered then
        None
    else
        match structural committed with
        | Some failure -> Some failure
        | None ->
            let before = committed.Split '\n'
            let after = rendered.Split '\n'

            let at (lines: string array) i =
                if i < lines.Length then lines[i] else "(end of file)"

            let line =
                Seq.initInfinite id
                |> Seq.find (fun i -> i >= before.Length && i >= after.Length || at before i <> at after i)

            Some(
                sprintf
                    "The committed %s is not what the renderer writes (first difference at line %d: committed `%s`, rendered `%s`). The structural diff is empty, so a schema step or a recorded field it does not cover moved. Regenerate the baseline (TOOLUP_APPROVE=composition) and commit the %s edit in the same PR."
                    file
                    (line + 1)
                    ((at before line).Trim())
                    ((at after line).Trim())
                    file
            )

/// Why the committed composition baseline is not what the renderer writes,
/// or `None` when it is; a structural difference is reported through
/// `CompositionDiff`.
let private baselineVerdict (committed: string) (rendered: string) : string option =
    textVerdict
        "composition-baseline.json"
        (fun committed ->
            let delta =
                CompositionDiff.diff
                    (JsonSerializer.Deserialize<CompositionManifest>(committed, jsonOptions))
                    (JsonSerializer.Deserialize<CompositionManifest>(rendered, jsonOptions))

            if CompositionDiff.isEmpty delta then
                None
            else
                Some(
                    sprintf
                        "Composition drift vs the committed baseline:\n%s\n\nIf this change is intentional, regenerate the baseline (TOOLUP_APPROVE=composition) and commit the composition-baseline.json edit in the same PR so the change is reviewed."
                        (CompositionDiff.render delta)
                ))
        committed
        rendered

/// The event-topology baseline's verdict over `topology`'s render.
let private topologyVerdict (topology: EventTopology) (committed: string) : string option =
    textVerdict
        "event-topology-baseline.json"
        (fun committed ->
            let baseline =
                JsonSerializer.Deserialize<EventTopologyWireEntry list>(committed, jsonOptions)
                |> EventTopology.ofWire

            let delta = EventTopology.diff baseline topology

            if EventTopology.isEmptyDelta delta then
                None
            else
                Some(
                    sprintf
                        "Event-topology drift vs the committed baseline:\n%s\n\nIf this change is intentional, regenerate the baseline (TOOLUP_APPROVE=composition) and commit the event-topology-baseline.json edit in the same PR so the messaging-graph change is reviewed."
                        (EventTopology.renderDelta delta)
                ))
        committed
        (serialiseTopology topology)

/// The data-footprint baseline's verdict over `signature`'s render.
let private footprintVerdict (signature: FootprintSignature) (committed: string) : string option =
    textVerdict
        "data-footprint-baseline.json"
        (fun committed ->
            let baseline =
                JsonSerializer.Deserialize<DataFootprintWireEntry list>(committed, jsonOptions)
                |> DataFootprint.ofWire

            let delta = DataFootprint.diff baseline signature

            if DataFootprint.isEmptyDelta delta then
                None
            else
                Some(
                    sprintf
                        "Data-footprint drift vs the committed baseline:\n%s\n\nIf this change is intentional, regenerate the baseline (TOOLUP_APPROVE=composition) and commit the data-footprint-baseline.json edit in the same PR so the data-at-rest change is reviewed."
                        (DataFootprint.renderDelta delta)
                ))
        committed
        (serialiseFootprint signature)

/// The authorization-surface baseline's verdict over `surface`'s render.
let private authorizationVerdict (surface: AuthorizationSurface) (committed: string) : string option =
    textVerdict
        "authorization-surface-baseline.json"
        (fun committed ->
            let baseline =
                JsonSerializer.Deserialize<AuthorizationSurfaceWireEntry list>(committed, jsonOptions)
                |> AuthorizationSurface.ofWire

            let delta = AuthorizationSurface.diff baseline surface

            if AuthorizationSurface.isEmptyDelta delta then
                None
            else
                Some(
                    sprintf
                        "Authorization-surface drift vs the committed baseline:\n%s\n\nIf this change is intentional, regenerate the baseline (TOOLUP_APPROVE=composition) and commit the authorization-surface-baseline.json edit in the same PR so the exposure change is reviewed."
                        (AuthorizationSurface.renderDelta delta)
                ))
        committed
        (serialiseAuthorizationSurface surface)

/// The rule-manifest baseline's verdict over `document`'s render.
let private ruleManifestVerdict (document: RuleManifestWireDocument) (committed: string) : string option =
    textVerdict
        "rule-manifest-baseline.json"
        (fun committed ->
            let baseline =
                JsonSerializer.Deserialize<RuleManifestWireDocument>(committed, jsonOptions)

            if baseline = document then
                None
            else
                Some(
                    sprintf
                        "Rule-manifest drift vs the committed baseline:\n%s\n\nIf this change is intentional, bump the affected rule's version in CompositionRuleVersions.overrides per the discipline (patch = message / fix, minor = tightening, major = meaning change), regenerate the baseline (TOOLUP_APPROVE=composition) and commit the rule-manifest-baseline.json edit in the same PR so the change to what preflight MEANS is reviewed."
                        (renderRuleManifestDelta baseline document)
                ))
        committed
        (serialiseRuleManifest document)

let private gate = test "reference composition matches the committed baseline" {
    let rendered = serialise (referenceManifest ())
    let path = baselinePath ()

    if approveModeOn () then
        Directory.CreateDirectory(Path.GetDirectoryName path) |> ignore
        File.WriteAllText(path, rendered)
    elif not (File.Exists path) then
        failtestf
            "no committed composition baseline at %s. Generate it with TOOLUP_APPROVE=composition and commit composition-baselines/composition-baseline.json in the same PR."
            path
    else
        match baselineVerdict (File.ReadAllText path) rendered with
        | Some failure -> failtest failure
        | None -> ()
}

/// The same gate over the derived event topology: a new edge,
/// a removed subscriber, or a dropped emitter fails CI until the change is
/// acknowledged by regenerating the golden file in the same PR. The
/// failure is rendered through `EventTopology.renderDelta`, so an operator
/// sees which component stopped talking to which.
let private topologyGate = test "reference event topology matches the committed baseline" {
    let topology = referenceTopology ()
    let rendered = serialiseTopology topology
    let path = topologyBaselinePath ()

    if approveModeOn () then
        Directory.CreateDirectory(Path.GetDirectoryName path) |> ignore
        File.WriteAllText(path, rendered)
    elif not (File.Exists path) then
        failtestf
            "no committed event-topology baseline at %s. Generate it with TOOLUP_APPROVE=composition and commit composition-baselines/event-topology-baseline.json in the same PR."
            path
    else
        match topologyVerdict topology (File.ReadAllText path) with
        | Some failure -> failtest failure
        | None -> ()
}

/// The same gate over the derived data footprint: a component
/// that starts persisting a class, stops persisting one, or has its class
/// re-classified as personal data fails CI until the change is acknowledged
/// by regenerating the golden file in the same PR. The failure is rendered
/// through `DataFootprint.renderDelta`, so an operator sees which component
/// started storing what, and whether it is PII.
let private footprintGate = test "reference data footprint matches the committed baseline" {
    let signature = referenceFootprint ()
    let rendered = serialiseFootprint signature
    let path = footprintBaselinePath ()

    if approveModeOn () then
        Directory.CreateDirectory(Path.GetDirectoryName path) |> ignore
        File.WriteAllText(path, rendered)
    elif not (File.Exists path) then
        failtestf
            "no committed data-footprint baseline at %s. Generate it with TOOLUP_APPROVE=composition and commit composition-baselines/data-footprint-baseline.json in the same PR."
            path
    else
        match footprintVerdict signature (File.ReadAllText path) with
        | Some failure -> failtest failure
        | None -> ()
}

/// The same gate over the derived authorization surface: an
/// endpoint that becomes reachable without authentication, a requirement
/// that is weakened, or a newly-exposed surface fails CI until the change
/// is acknowledged by regenerating the golden file in the same PR. The
/// failure is rendered through `AuthorizationSurface.renderDelta`, which
/// leads with the severity and marks the anonymous-reachable additions —
/// so the reviewer sees the attack-surface growth, not just a JSON diff.
let private authorizationGate = test "reference authorization surface matches the committed baseline" {
    let surface = referenceAuthorizationSurface ()
    let rendered = serialiseAuthorizationSurface surface
    let path = authorizationBaselinePath ()

    if approveModeOn () then
        Directory.CreateDirectory(Path.GetDirectoryName path) |> ignore
        File.WriteAllText(path, rendered)
    elif not (File.Exists path) then
        failtestf
            "no committed authorization-surface baseline at %s. Generate it with TOOLUP_APPROVE=composition and commit composition-baselines/authorization-surface-baseline.json in the same PR."
            path
    else
        match authorizationVerdict surface (File.ReadAllText path) with
        | Some failure -> failtest failure
        | None -> ()
}

/// The same gate over the versioned rule manifest: a rule
/// added, removed, tightened, or reworded fails CI until the change is
/// acknowledged by regenerating the golden file in the same PR. The
/// failure classifies the bump, so the reviewer is told whether prior
/// conclusions still hold — the whole reason the rules carry versions.
let private ruleManifestGate = test "shipped rule manifest matches the committed baseline" {
    let document = ruleManifestDocument ()
    let rendered = serialiseRuleManifest document
    let path = ruleManifestBaselinePath ()

    if approveModeOn () then
        Directory.CreateDirectory(Path.GetDirectoryName path) |> ignore
        File.WriteAllText(path, rendered)
    elif not (File.Exists path) then
        failtestf
            "no committed rule-manifest baseline at %s. Generate it with TOOLUP_APPROVE=composition and commit composition-baselines/rule-manifest-baseline.json in the same PR."
            path
    else
        match ruleManifestVerdict document (File.ReadAllText path) with
        | Some failure -> failtest failure
        | None -> ()
}

/// The default deployment's DI descriptor list, in order.
/// Moving the companions' registrations from closures folded into
/// `Extensions.ServiceConfig` onto `ServerApp.Contributions` must change
/// the SHAPE of composition, never its membership or order (GP 11 / GP 13),
/// so a default deployment is composed through `ServerApp.run` on a real
/// host and its descriptor list — service type, lifetime, position — is
/// compared with the committed golden file. Implementation types are left
/// out on purpose: an instance or factory registration renders a
/// compiler-generated closure name that moves with unrelated edits.
let private defaultDescriptorsBaselinePath () =
    Path.Combine(repoRoot (), "composition-baselines", "default-service-descriptors.txt")

/// Compose `ServerApp.empty` (with the storage, logger, port and public
/// directory a host needs to start) through `ServerApp.run`, capture the
/// service collection the composition registers into, and stop the host
/// once it has started. One line per descriptor: `<service type>\t<lifetime>`.
/// Registrations the framework adds on one operating system and not
/// another, which the gate leaves out so that a baseline regenerated on a
/// Windows workstation is the list CI checks on Linux. Each is named for
/// what registers it, not guessed from a name:
///
/// - Kestrel's named-pipe and QUIC transports (`AddNamedPipes`,
///   `AddQuic`): the listener factories, their options, and the
///   `MemoryPoolMetrics` the named-pipe transport registers a second time.
/// - `ObjectPoolProvider`: the named-pipe transport registers it as a
///   singleton first, so routing's later transient `TryAdd` lands on Linux
///   and not on Windows; the gate leaves the service out on both.
/// - The Windows event-log logger provider, and the filter the default
///   host builder adds for it (`AddFilter<EventLogLoggerProvider>`), which
///   renders as a `ConfigureNamedOptions<LoggerFilterOptions>` instance and
///   is told apart by the provider type its closure's method was
///   instantiated over.
/// - Data protection's registry policy resolver.
let private platformSpecific (d: Microsoft.Extensions.DependencyInjection.ServiceDescriptor) : bool =
    let windowsOnly (t: Type) =
        not (isNull t)
        && (let n = string t.FullName

            n.StartsWith "Microsoft.AspNetCore.Server.Kestrel.Transport.NamedPipes"
            || n.StartsWith "Microsoft.AspNetCore.Server.Kestrel.Transport.Quic"
            || n.StartsWith "Microsoft.Extensions.Logging.EventLog."
            || n = "Microsoft.AspNetCore.DataProtection.RegistryPolicyResolver")

    let perTransport (t: Type) =
        t.FullName = "Microsoft.AspNetCore.MemoryPoolMetrics"
        || t.FullName = "Microsoft.Extensions.ObjectPool.ObjectPoolProvider"

    // A generic PARAMETER (`ILogger<TCategoryName>`'s `T`) declares the
    // type that declares it, so the walk stops at one and descends only
    // into a constructed type's arguments.
    let rec mentionsWindowsOnly (t: Type) =
        not (isNull t)
        && not t.IsGenericParameter
        && (windowsOnly t
            || (t.IsConstructedGenericType
                && t.GetGenericArguments() |> Array.exists mentionsWindowsOnly)
            || mentionsWindowsOnly t.DeclaringType)

    let closureMentionsWindowsOnly (instance: obj) =
        not (isNull instance)
        && instance
            .GetType()
            .GetFields(
                Reflection.BindingFlags.Instance
                ||| Reflection.BindingFlags.Public
                ||| Reflection.BindingFlags.NonPublic
            )
           |> Array.exists (fun f ->
               match f.GetValue instance with
               | :? Delegate as del ->
                   mentionsWindowsOnly del.Method.DeclaringType
                   || (del.Method.IsGenericMethod
                       && del.Method.GetGenericArguments() |> Array.exists mentionsWindowsOnly)
               | _ -> false)

    mentionsWindowsOnly d.ServiceType
    || perTransport d.ServiceType
    || windowsOnly d.ImplementationType
    || closureMentionsWindowsOnly d.ImplementationInstance

let private defaultDeploymentDescriptors () : string list =
    use publicDir = TempDir.create "descriptor-baseline"

    let port =
        let listener = new Net.Sockets.TcpListener(Net.IPAddress.Loopback, 0)
        listener.Start()
        let p = (listener.LocalEndpoint :?> Net.IPEndPoint).Port
        listener.Stop()
        p

    let started =
        Threading.Tasks.TaskCompletionSource<Microsoft.Extensions.Hosting.IHostApplicationLifetime>(
            Threading.Tasks.TaskCreationOptions.RunContinuationsAsynchronously
        )

    let mutable captured: Microsoft.Extensions.DependencyInjection.IServiceCollection option =
        None

    let capture (services: Microsoft.Extensions.DependencyInjection.IServiceCollection) =
        captured <- Some services

        Microsoft.Extensions.DependencyInjection.ServiceCollectionServiceExtensions.AddSingleton<
            Microsoft.Extensions.Hosting.IHostedService
         >(
            services,
            fun (sp: IServiceProvider) ->
                let lifetime =
                    sp.GetService(typeof<Microsoft.Extensions.Hosting.IHostApplicationLifetime>)
                    :?> Microsoft.Extensions.Hosting.IHostApplicationLifetime

                { new Microsoft.Extensions.Hosting.IHostedService with
                    member _.StartAsync _ =
                        lifetime.ApplicationStarted.Register(fun () -> started.TrySetResult lifetime |> ignore)
                        |> ignore

                        Threading.Tasks.Task.CompletedTask

                    member _.StopAsync _ = Threading.Tasks.Task.CompletedTask
                }
        )

    let app =
        ServerApp.empty
        |> ServerApp.withConfig {
            ServerConfig.defaults with
                Port = port
                PublicPath = publicDir.Path
                SecurityPosture = {
                    ServerConfig.defaults.SecurityPosture with
                        TrustForwardedHeaders = false
                }
        }
        |> ServerApp.withExtensions {
            ComposeExtensions.empty with
                ServiceConfig = Some capture
        }
        |> ServerApp.withStorage (Fakes.standardBlobStorage ())
        |> ServerApp.withLogger Logger.silent

    let culture = Globalization.CultureInfo.DefaultThreadCurrentCulture
    let uiCulture = Globalization.CultureInfo.DefaultThreadCurrentUICulture

    let running =
        Threading.Tasks.Task.Factory.StartNew(
            (fun () -> ServerApp.run app),
            Threading.Tasks.TaskCreationOptions.LongRunning
        )

    try
        let first =
            Threading.Tasks.Task.WaitAny(
                [|
                    started.Task :> Threading.Tasks.Task
                    running :> Threading.Tasks.Task
                    Threading.Tasks.Task.Delay(TimeSpan.FromSeconds 60.0)
                |]
            )

        if first <> 0 then
            if running.IsFaulted then
                raise running.Exception.InnerException

            failtest "the default deployment's host did not start"

        match captured with
        | None -> failtest "the consumer's ServiceConfig never ran"
        | Some services ->
            services
            |> Seq.filter (platformSpecific >> not)
            |> Seq.map (fun d -> sprintf "%s\t%O" (d.ServiceType.ToString()) d.Lifetime)
            |> List.ofSeq
    finally
        if started.Task.IsCompletedSuccessfully then
            started.Task.Result.StopApplication()
            running.Wait(TimeSpan.FromSeconds 30.0) |> ignore

        Globalization.CultureInfo.DefaultThreadCurrentCulture <- culture
        Globalization.CultureInfo.DefaultThreadCurrentUICulture <- uiCulture

/// The descriptor baseline's verdict over `lines`: the committed text must
/// be exactly their render, and a different list is reported in full.
let private descriptorsVerdict (lines: string list) (committed: string) : string option =
    textVerdict
        "default-service-descriptors.txt"
        (fun committed ->
            let baseline =
                committed.Split('\n', StringSplitOptions.RemoveEmptyEntries) |> List.ofArray

            if baseline = lines then
                None
            else
                let at (xs: string list) i =
                    if i < xs.Length then List.item i xs else "<absent>"

                let first =
                    Seq.init (max baseline.Length lines.Length) id
                    |> Seq.find (fun i -> at baseline i <> at lines i)

                // The first difference locates an ORDER change; the two
                // multiset differences name a MEMBERSHIP change in full, so a
                // reader of a CI log can see every descriptor the running
                // machine registers that the baseline's did not, and the
                // reverse, without reproducing the environment.
                let onlyIn (xs: string list) (ys: string list) =
                    let have = ys |> List.countBy id |> Map.ofList

                    xs
                    |> List.countBy id
                    |> List.collect (fun (line, n) ->
                        let m = have |> Map.tryFind line |> Option.defaultValue 0
                        List.replicate (max 0 (n - m)) line)

                let render (xs: string list) =
                    match xs with
                    | [] -> "  (none)"
                    | _ -> xs |> List.map (sprintf "  %s") |> String.concat "\n"

                Some(
                    sprintf
                        "A default deployment's DI descriptor list moved (baseline %d descriptors, now %d; first difference at position %d: baseline '%s', now '%s'). A composition refactor must not change membership or order (GP 11). If the change is intentional, regenerate the baseline (TOOLUP_APPROVE=composition) and commit the default-service-descriptors.txt edit in the same PR.\nOnly in the baseline:\n%s\nOnly in this run:\n%s\nThis run's full list (%d):\n%s"
                        baseline.Length
                        lines.Length
                        first
                        (at baseline first)
                        (at lines first)
                        (render (onlyIn baseline lines))
                        (render (onlyIn lines baseline))
                        lines.Length
                        (render lines)
                ))
        committed
        (String.concat "\n" lines + "\n")

let private defaultDescriptorsGate = test "a default deployment's service descriptors match the committed baseline" {
    let lines = defaultDeploymentDescriptors ()
    let path = defaultDescriptorsBaselinePath ()

    if approveModeOn () then
        Directory.CreateDirectory(Path.GetDirectoryName path) |> ignore
        File.WriteAllText(path, String.concat "\n" lines + "\n")
    elif not (File.Exists path) then
        failtestf
            "no committed descriptor baseline at %s. Generate it with TOOLUP_APPROVE=composition and commit composition-baselines/default-service-descriptors.txt in the same PR."
            path
    else
        match descriptorsVerdict lines (File.ReadAllText path) with
        | Some failure -> failtest failure
        | None -> ()
}

// ── Gate-mechanism fixtures: the load-bearing logic is the diff-driven
//    comparison; pin that it fails-closed on a regression and round-trips
//    the baseline JSON faithfully — WITHOUT touching the committed file. ──

let private mechanism =
    testList "gate mechanism" [

        // The reference manifest must diff clean against itself — otherwise
        // the gate would false-positive on every run.
        test "the reference composition diffs clean against itself" {
            let m = referenceManifest ()
            Expect.isTrue (CompositionDiff.isEmpty (CompositionDiff.diff m m)) "a manifest is identical to itself"
        }

        // The baseline persistence format must round-trip losslessly — if a
        // converter mangled a field, the gate would false-positive forever.
        test "the manifest round-trips through the baseline JSON format" {
            let m = referenceManifest ()
            let back = JsonSerializer.Deserialize<CompositionManifest>(serialise m, jsonOptions)

            Expect.isTrue
                (CompositionDiff.isEmpty (CompositionDiff.diff m back))
                "serialize -> deserialize preserves the composition structurally"
        }

        // A silently-dropped module trips the gate with a readable delta.
        test "a dropped module trips the gate with a readable delta" {
            let baseline = referenceManifest ()

            let regressed = {
                baseline with
                    Modules = baseline.Modules |> List.tail
            }

            let delta = CompositionDiff.diff baseline regressed
            Expect.isFalse (CompositionDiff.isEmpty delta) "a dropped module is not an empty diff"
            Expect.isNonEmpty delta.ModulesRemoved "the drop surfaces as a removed module"

            Expect.stringContains
                (CompositionDiff.render delta)
                "Modules"
                "the readable failure names the Modules section"
        }

        // A silently-dropped audit-sink companion trips the gate.
        test "a dropped companion trips the gate" {
            let baseline = referenceManifest ()

            let regressed = { baseline with CompanionSlots = [] }

            let delta = CompositionDiff.diff baseline regressed
            Expect.isFalse (CompositionDiff.isEmpty delta) "dropping the companion is not an empty diff"
            Expect.isNonEmpty delta.CompanionSlotsRemoved "the drop surfaces as a removed companion slot"
        }

        // A committed file the renderer would rewrite must fail even when
        // every field the structural diff reads agrees: a baseline written
        // before the config-key and pipeline schema steps is stale.
        test "a baseline behind the renderer fails the gate" {
            let current = referenceManifest ()

            let behind = {
                current with
                    SchemaVersion = CompositionManifest.PlanSchemaVersion
                    SealedConfigKeys = []
                    Pipeline = []
            }

            Expect.isTrue
                (CompositionDiff.isEmpty (CompositionDiff.diff behind current))
                "the fixture differs only in what the structural diff does not read"

            match baselineVerdict (serialise behind) (serialise current) with
            | Some failure ->
                Expect.stringContains failure "not what the renderer writes" "the failure names a stale baseline"
            | None -> failtest "a baseline two schema steps behind the renderer passed the gate"
        }

        test "a baseline equal to the render passes the gate, whatever its line endings" {
            let rendered = serialise (referenceManifest ())

            Expect.isNone (baselineVerdict rendered rendered) "the render is its own baseline"

            Expect.isNone
                (baselineVerdict (rendered.Replace("\n", "\r\n")) rendered)
                "a checkout with CRLF line endings is the same baseline"
        }

        // Every other baseline is held to its render as the composition one
        // is: a committed file its structural diff reads as equal, but which
        // the renderer would rewrite, is stale.
        test "every golden file is held to its render, not only to its structural diff" {
            let restaged (text: string) = text.Replace("\n", "\n ")

            let expectStale (name: string) (verdict: string -> string option) (rendered: string) =
                Expect.isNone (verdict rendered) $"{name}: the render is its own baseline"

                Expect.isNone
                    (verdict (rendered.Replace("\n", "\r\n")))
                    $"{name}: a checkout with CRLF line endings is the same baseline"

                match verdict (restaged rendered) with
                | Some failure ->
                    Expect.stringContains
                        failure
                        "not what the renderer writes"
                        $"{name}: the failure names a stale baseline"
                | None -> failtest $"{name}: a baseline the renderer would rewrite passed the gate"

            let topology = referenceTopology ()
            expectStale "event topology" (topologyVerdict topology) (serialiseTopology topology)

            let footprint = referenceFootprint ()
            expectStale "data footprint" (footprintVerdict footprint) (serialiseFootprint footprint)

            let surface = referenceAuthorizationSurface ()
            expectStale "authorization surface" (authorizationVerdict surface) (serialiseAuthorizationSurface surface)

            let document = ruleManifestDocument ()
            expectStale "rule manifest" (ruleManifestVerdict document) (serialiseRuleManifest document)

            let lines = [ "IFirst -> First"; "ISecond -> Second" ]
            Expect.isNone (descriptorsVerdict lines "IFirst -> First\nISecond -> Second\n") "descriptors: the render"

            match descriptorsVerdict lines "IFirst -> First\n\nISecond -> Second\n" with
            | Some failure -> Expect.stringContains failure "not what the renderer writes" "descriptors: stale"
            | None -> failtest "descriptors: a baseline the renderer would rewrite passed the gate"
        }

        // The approval must write the same file on every machine: a value
        // set in the process environment never reaches the reference
        // manifest. The key is one the seal records by value, so a leak here
        // is a machine's value written into the golden file.
        test "no environment value reaches the reference manifest" {
            let key =
                ConfigKeys.keys
                |> List.find (fun k ->
                    k.EnvVar = ConfigKeys.Names.initialPlatformAdmin
                    && k.Seal = ConfigKeys.SealPosture.SealValue)

            let sentinel = Guid.NewGuid().ToString()
            let prior = Environment.GetEnvironmentVariable key.EnvVar

            let withValue, withoutValue =
                try
                    Environment.SetEnvironmentVariable(key.EnvVar, sentinel)
                    let withValue = serialise (referenceManifest ())
                    Environment.SetEnvironmentVariable(key.EnvVar, null)
                    withValue, serialise (referenceManifest ())
                finally
                    Environment.SetEnvironmentVariable(key.EnvVar, prior)

            Expect.isFalse (withValue.Contains sentinel) "the environment's value is not written into the manifest"
            Expect.equal withValue withoutValue "the render is the same with and without the variable set"

            Expect.isTrue
                ((referenceManifest ()).SealedConfigKeys
                 |> List.exists (fun k -> k.Name = key.EnvVar))
                "the key is still recorded by name, so the fixture exercises a sealed key"
        }

        // The same two properties for the topology gate.
        test "the reference topology diffs clean against itself" {
            let t = referenceTopology ()

            Expect.isTrue (EventTopology.isEmptyDelta (EventTopology.diff t t)) "a topology is identical to itself"
        }

        test "the topology round-trips through the baseline JSON format" {
            let t = referenceTopology ()

            let back =
                JsonSerializer.Deserialize<EventTopologyWireEntry list>(serialiseTopology t, jsonOptions)
                |> EventTopology.ofWire

            Expect.isTrue
                (EventTopology.isEmptyDelta (EventTopology.diff t back))
                "serialize -> deserialize preserves the topology structurally"
        }

        test "a severed messaging edge trips the topology gate" {
            let baseline = referenceTopology ()
            // The subscriber module drops out of the composition.
            let regressed = EventTopology.ofModules [ List.head (referenceModules ()) ]

            let delta = EventTopology.diff baseline regressed
            Expect.isFalse (EventTopology.isEmptyDelta delta) "a dropped subscriber is not an empty diff"

            Expect.isNonEmpty delta.SubscriptionsRemoved "the drop surfaces as removed subscriptions"

            Expect.stringContains
                (EventTopology.renderDelta delta)
                "Subscriptions"
                "the readable failure names the Subscriptions section"
        }

        // The same two properties for the footprint gate.
        test "the reference footprint diffs clean against itself" {
            let f = referenceFootprint ()

            Expect.isTrue (DataFootprint.isEmptyDelta (DataFootprint.diff f f)) "a footprint is identical to itself"
        }

        test "the footprint round-trips through the baseline JSON format" {
            let f = referenceFootprint ()

            let back =
                JsonSerializer.Deserialize<DataFootprintWireEntry list>(serialiseFootprint f, jsonOptions)
                |> DataFootprint.ofWire

            Expect.isTrue
                (DataFootprint.isEmptyDelta (DataFootprint.diff f back))
                "serialize -> deserialize preserves the footprint structurally"
        }

        test "a newly-persisted PII class trips the footprint gate" {
            let baseline = referenceFootprint ()

            let regressed =
                baseline
                |> DataFootprint.reclassify [ DataClass.pii "SalesData" EntityClass DataObjectStoreSeam ]

            let delta = DataFootprint.diff baseline regressed
            Expect.isFalse (DataFootprint.isEmptyDelta delta) "a PII re-classification is not an empty diff"

            Expect.stringContains
                (DataFootprint.renderDelta delta)
                "PII"
                "the readable failure says the class now carries personal data"
        }

        // The same two properties for the authorization gate.
        test "the reference authorization surface diffs clean against itself" {
            let s = referenceAuthorizationSurface ()

            Expect.isTrue
                (AuthorizationSurface.isEmptyDelta (AuthorizationSurface.diff s s))
                "a surface is identical to itself"
        }

        test "the authorization surface round-trips through the baseline JSON format" {
            let s = referenceAuthorizationSurface ()

            let back =
                JsonSerializer.Deserialize<AuthorizationSurfaceWireEntry list>(
                    serialiseAuthorizationSurface s,
                    jsonOptions
                )
                |> AuthorizationSurface.ofWire

            Expect.isTrue
                (AuthorizationSurface.isEmptyDelta (AuthorizationSurface.diff s back))
                "serialize -> deserialize preserves the surface structurally"
        }

        test "a newly anonymous-reachable endpoint trips the authorization gate at critical severity" {
            let baseline = referenceAuthorizationSurface ()

            // The admin sub-tree is opened to anonymous callers — the
            // single highest-signal change this gate exists to catch.
            let regressed =
                AuthorizationSurface.ofModules [
                    ServerModule.create "Orders"
                    |> ServerModule.withComponentId "orders-service"
                    |> ServerModule.withRoutePrefix "/api/orders/admin/"
                    |> ServerModule.withDefaultSurfaceRequirement SurfaceRequirement.public_
                ]

            let delta = AuthorizationSurface.diff baseline regressed

            Expect.isFalse (AuthorizationSurface.isEmptyDelta delta) "an opened endpoint is not an empty diff"

            Expect.equal
                (AuthorizationSurface.severity delta)
                CriticalAuthorizationDrift
                "a new anonymous-reachable entry is the critical class"

            let rendered = AuthorizationSurface.renderDelta delta
            Expect.stringContains rendered "CRITICAL" "the readable failure leads with the severity"

            Expect.stringContains rendered "/api/orders/admin/" "and names the endpoint that became reachable"
        }

        // The same two properties for the rule-manifest gate.
        test "the rule manifest round-trips through the baseline JSON format" {
            let document = ruleManifestDocument ()

            let back =
                JsonSerializer.Deserialize<RuleManifestWireDocument>(serialiseRuleManifest document, jsonOptions)

            Expect.equal back document "serialize -> deserialize preserves the published rule manifest"
        }

        test "a tightened rule trips the rule-manifest gate and is reported as a tightening" {
            let baseline = ruleManifestDocument ()

            // The first rule tightens: strictly more compositions now
            // fail, so every prior pass under 1.0.0 stops being evidence.
            let regressed = {
                baseline with
                    Rules =
                        match baseline.Rules with
                        | first :: rest -> { first with Version = "1.1.0" } :: rest
                        | [] -> []
            }

            Expect.notEqual regressed baseline "a version bump is not an empty diff"

            let rendered = renderRuleManifestDelta baseline regressed

            Expect.stringContains rendered "TIGHTENED" "the readable failure says prior passes are no longer evidence"

            Expect.stringContains rendered (List.head baseline.Rules).Rule "and names the rule that moved"
        }

        test "a reworded rule with no version bump is reported as a missing patch bump" {
            let baseline = ruleManifestDocument ()

            let regressed = {
                baseline with
                    Rules =
                        match baseline.Rules with
                        | first :: rest ->
                            {
                                first with
                                    RuleDescription = first.RuleDescription + " (reworded)"
                            }
                            :: rest
                        | [] -> []
            }

            let rendered = renderRuleManifestDelta baseline regressed

            Expect.stringContains
                rendered
                "NO version bump"
                "a message change without a patch bump is called out, not silently accepted"
        }
    ]

let tests =
    testList "CompositionBaseline" [
        gate
        topologyGate
        footprintGate
        authorizationGate
        ruleManifestGate
        defaultDescriptorsGate
        mechanism
    ]