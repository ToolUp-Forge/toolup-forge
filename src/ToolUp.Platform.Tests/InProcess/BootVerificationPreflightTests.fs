module ToolUp.Platform.Tests.InProcess.BootVerificationPreflightTests

open System
open System.IO
open Expecto
open ToolUp.Platform
open ToolUp.Platform.Tests.InProcess.BuildTranscriptTests
open ToolUp.Platform.Infra
open ToolUp.Platform.Jobs
open ToolUp.Platform.Audit
open ToolUp.Platform.Compose
open ToolUp.Platform.Testing

// ─── Boot verification preflight + the verified profile ──
//
// Two claims carry this phase, and each is probed in BOTH directions
// rather than only the one that would pass:
//
//   * An honest deployment verifies. Probed because a preflight that
//     refused everything would satisfy every tamper test perfectly and
//     be useless.
//   * A tampered one does not. Probed separately per axis — a seal
//     broken, an artifact edited, a binding swapped from another deploy,
//     a composition that gained a module — because a check that only
//     ever caught one of them would look identical on a summary line.
//
// The gate half is probed the same way: a composition inside its
// declared envelope serves, and one exceeding it is refused with the
// component and the envelope named on the audit row. A refusal nobody
// can attribute is not enforcement, it is noise.

// ─── Doubles ─────────────────────────────────────────────────────────

/// Every `(scopeId, event)` a recording audit log was handed, in order.
let private auditRows (audit: TestAuditLog) =
    audit.Records |> List.map (fun r -> r.StreamKey, r.Event)

/// Wait for `count` rows to land.
///
/// The gate's deny observer is fire-and-forget by contract
/// (`Async.Start` onto the thread pool) — a refusal must not wait
/// on an audit backend — so a test asserting on the row has to wait
/// for the write it deliberately did not await. Event-driven, not
/// polled: the wait wakes on every recorded row, so this returns the
/// instant the `count`-th row lands, and the cap only bites when the
/// rows are not coming at all. A timeout fails HERE, naming what did
/// arrive — a 5s wall-clock poll once expired under machine load
/// and the failure blamed the downstream ledger claim instead of
/// the scheduler (2026-08-24, VerifyAll beside a second pack).
let private waitForRows (count: int) (audit: TestAuditLog) =
    let cap = TimeSpan.FromSeconds 30.0

    if not (audit.Recording.WaitUntil((fun rows -> List.length rows >= count), cap)) then
        failtestf
            "audit wait: %d of %d expected row(s) arrived within %.0fs — with an event-driven wait this long the deny observer's write never happened (it is not merely late); the ledger assertion after this wait has NOT been evaluated"
            audit.Recording.Count
            count
            cap.TotalSeconds

/// A dispatcher that declares no isolation posture — the shape every
/// pre-478 companion has.
type private PlainDispatcher() =
    let submitted = ResizeArray<ExternalWorkSpec>()
    member _.Submitted = List.ofSeq submitted

    interface IExternalComputeDispatcher with
        member _.Capabilities = BackendCapabilities.none
        member _.Backend = "plain-backend"

        member _.Submit(_scopeId, spec) = async {
            submitted.Add spec

            return
                Ok {
                    HandleId = Guid.Empty
                    Backend = "plain-backend"
                    ScopeId = "scope"
                    NativeRef = "ref-1"
                    SubmittedAt = DateTime.UnixEpoch
                }
        }

        member _.Poll(_handle) = async { return ExternalOutcome.Pending }

        member _.Cancel(_handle) = async { return () }

// ─── Fixtures ────────────────────────────────────────────────────────

let private manifest: DeployManifest = {
    DeployManifest.empty with
        App = {
            Name = "Example"
            Slug = "example"
            Region = "eu-west"
        }
        Runtime = {
            DeployManifest.empty.Runtime with
                Framework = "dotnet:10"
        }
}

let private baseRecord =
    DeployRecord.create "deploy-1" "tenant-1" "build-1" manifest DeployProvenance.none

/// A composition with one of every shape the manifest carries, so a
/// perturbation of any of them has somewhere to land.
let private composition: CompositionManifest =
    CompositionManifest.build
        [ CompositionManifest.moduleEntry ("Reports", ComponentId.ofModule "reports") ]
        [
            CompositionManifest.companionSlotEntry "IBlobStorage"
            CompositionManifest.companionImplEntry "IAuditSink" "ledger"
        ]
        [ CompositionManifest.dataTypeEntry "sales" ] [ CompositionManifest.toolEntry "reports.summarise" ] [
            CompositionManifest.knob "ProcessProfile" "AllInOne"
            CompositionManifest.knob "RateLimiter" "NoRateLimiter"
        ]

// ─── Fixtures — canonical-method visibility ────────────────

/// A composition carrying one grounding metric, optionally declaring a
/// canonical-method selector for it.
let private grounded (selector: string option) : CompositionManifest =
    let withMetric =
        CompositionManifest.build [] [] [] [] [ CompositionManifest.knob "FactStore" "EnabledFactStore" ]
        |> CompositionManifest.withGrounding [ CompositionManifest.metricEntry "revenue" ] []

    match selector with
    | None -> withMetric |> CompositionManifest.withCanonicalMethods []
    | Some s ->
        withMetric
        |> CompositionManifest.withCanonicalMethods [ { MetricId = "revenue"; Selector = s } ]

/// The pre-694 projection of a manifest, as a binding sealed before that
/// phase actually deserialises: no schema field at all (so `0`) and no
/// canonical-method list (so `null`).
///
/// Both halves matter. A test that set `SchemaVersion = 1` and
/// `CanonicalMethods = []` would exercise the version gate without ever
/// touching the null-list read path, which is the half that faults rather
/// than misreports.
let private asLegacy (manifest: CompositionManifest) : CompositionManifest = {
    manifest with
        SchemaVersion = 0
        CanonicalMethods = Unchecked.defaultof<MetricCanonicalMethod list>
}

// ─── Contribution-plan fixtures ──────────────────────────────────────

let private ordersOwner = ComponentId.ofModule "orders"
let private ledgerOwner = ComponentId.ofModule "ledger"
let private extraOwner = ComponentId.ofModule "extra"

/// The base plan: a service providing a seam, and routes requiring it.
let private basePlan: Contribution list = [
    Contribution.service ordersOwner id
    |> Contribution.provides [ SeamId "IOrderStore" ]
    Contribution.routes ledgerOwner []
    |> Contribution.requires [ SeamId "IOrderStore" ]
]

let private planApp (contributions: Contribution list) : ServerApp =
    contributions
    |> List.fold (fun app contribution -> ServerApp.addContribution contribution app) ServerApp.empty

/// The manifest this binary projects for a deployment contributing
/// `contributions`.
let private planned (contributions: Contribution list) : CompositionManifest =
    ServerApp.compositionManifest (planApp contributions)

/// A manifest as a schema-3 binary projected it: no `Plan` field, so it
/// deserialises as `null`.
let private asSchema3 (manifest: CompositionManifest) : CompositionManifest = {
    manifest with
        SchemaVersion = CompositionManifest.LiveInterfaceSchemaVersion
        Plan = Unchecked.defaultof<PlanEntry list>
}

/// The canonical form of `planned basePlan`, captured from the binary
/// BEFORE the plan joined the manifest (schema 3, no `Plan` field). The
/// `1:2` after the canonical-method framing version is the schema frame.
[<Literal>]
let private PreRecordedPlanCanonicalForm =
    "1:02:1120:ConfigDriftDetection22:NoConfigDriftDetection19:DataSubjectRequests8:Disabled11:EntityStore13:NoEntityStore9:FactStore11:NoFactStore12:JobScheduler14:NoJobScheduler15:MetricsEndpoint17:NoMetricsEndpoint13:PeerSubstrate15:NoPeerSubstrate14:ProcessProfile8:AllInOne11:RateLimiter13:NoRateLimiter9:SmokeTest11:NoSmokeTest13:UsageMetering15:NoUsageMetering46:toolup.compositionmanifest.canonicalmethods.v11:21:0"

/// A manifest as a schema-4 binary projected it: no `SealedConfigKeys`
/// field, so it deserialises as `null`.
let private asSchema4 (manifest: CompositionManifest) : CompositionManifest = {
    manifest with
        SchemaVersion = CompositionManifest.PlanSchemaVersion
        SealedConfigKeys = Unchecked.defaultof<ConfigKnob list>
}

/// The canonical form of `planned basePlan`, captured from the binary
/// BEFORE the seal-relevant config keys joined the manifest (schema 4).
[<Literal>]
let private PreRecordedConfigKeyCanonicalForm =
    "1:02:1120:ConfigDriftDetection22:NoConfigDriftDetection19:DataSubjectRequests8:Disabled11:EntityStore13:NoEntityStore9:FactStore11:NoFactStore12:JobScheduler14:NoJobScheduler15:MetricsEndpoint17:NoMetricsEndpoint13:PeerSubstrate15:NoPeerSubstrate14:ProcessProfile8:AllInOne11:RateLimiter13:NoRateLimiter9:SmokeTest11:NoSmokeTest13:UsageMetering15:NoUsageMetering46:toolup.compositionmanifest.canonicalmethods.v11:41:034:toolup.compositionmanifest.plan.v11:213:module:orders7:service1:01:111:IOrderStore13:module:ledger6:routes1:111:IOrderStore1:0"

/// A manifest whose config-key block is the registry's sealed rendering
/// over `values` (a key absent from the map is unset).
let private stating (values: Map<string, string>) (manifest: CompositionManifest) : CompositionManifest =
    manifest
    |> CompositionManifest.withConfigKeys (
        ConfigKeys.ConfigKeySeal.project (fun key -> Map.tryFind key values) ConfigKeys.keys
        |> List.map (fun (key, rendering) -> CompositionManifest.knob key rendering)
    )

let private sealer = StubSealer "boot-secret" :> IDeployRecordSealer

let private optionsFor
    (profile: CompositionProfile)
    (policy: BootVerificationPolicy)
    (record: SealedDeployRecord option)
    (binding: SealedCompositionBinding option)
    (auditLog: IAuditLog)
    : BootVerificationOptions =
    {
        Profile = profile
        Policy = policy
        Sealer = sealer
        Locate = (fun _ -> None)
        Record = record
        Binding = binding
        Transcript = None
        AuditLog = auditLog
        ScopeId = BootVerificationPreflight.PlatformScopeId
        MinimumLevel = None
        Attestor = RuntimeAttestor.unattested
    }

/// Seal a record + a binding over `recordedComposition`, the honest pair
/// a deployment is started with.
let private sealPair (record: DeployRecord) (recordedComposition: CompositionManifest) =
    async {
        let! seal = sealer.Seal(DeployRecords.canonicalBytes record)

        let seal =
            match seal with
            | Ok s -> s
            | Error e -> failwithf "fixture could not seal the record: %s" e

        let binding = BootVerificationPreflight.bindingFor record recordedComposition
        let! sealedBinding = BootVerificationPreflight.sealBinding sealer binding

        let sealedBinding =
            match sealedBinding with
            | Ok b -> b
            | Error e -> failwithf "fixture could not seal the binding: %s" e

        return { Record = record; Seal = seal }, sealedBinding
    }
    |> Async.RunSynchronously

let private verdictOf (options: BootVerificationOptions) (observed: CompositionManifest) =
    BootVerificationPreflight.verify options observed |> Async.RunSynchronously

// ─── Capability fixtures ─────────────────────────────────────────────

let private reportsId = ComponentId.ofModule "reports"

let private declaredPure: CapabilitySignature =
    Map.ofList [ reportsId, CompanionCapability.identity ]

let private effecting: CompanionCapability = {
    CompanionCapability.identity with
        Effect = Effecting
}

// ─── An unsealed start ─────────────────────────────────
//
// TOOLUP_ACCEPT_UNSEALED_START lets a host that declares a signed start
// start with no sealed deploy record on a developer's machine, and nowhere
// else. Each probe reads the environment through a stub, never the
// process's, so a suite run inside a container judges what it states.

/// A process environment holding exactly `pairs`.
let private envOf (pairs: (string * string) list) : string -> string option =
    fun name -> pairs |> List.tryFind (fst >> (=) name) |> Option.map snd

/// A local loopback run: no container, one replica, no bind address, no
/// public base URL.
let private localRun: ServerConfig = ServerConfig.defaults

/// Why `config` under `env` is not a local loopback run, through the one
/// predicate the start-up checks share.
let private notLocal (env: (string * string) list) (config: ServerConfig) =
    Config.ServerBinding.notLocalLoopbackWith (envOf env) (fun _ -> None) config

/// The start-up check's result over the listener `plan`, with the setting `accepted` or not.
let private unsealedStartCheckOn
    (plan: Config.ServerBinding.ListenPlan option)
    (accepted: bool)
    (env: (string * string) list)
    (config: ServerConfig)
    =
    let check =
        Config.ServerBinding.UnsealedStartValidator(plan, (fun () -> accepted), (fun () -> notLocal env config))
        :> ConfigValidation.IConfigValidator

    check.Validate() |> Async.RunSynchronously

/// A listener on the loopback default.
let private loopbackPlan: Config.ServerBinding.ListenPlan option =
    Some {
        Source = Config.ServerBinding.DefaultLoopback
        Urls = [ "http://127.0.0.1:5000" ]
    }

/// The start-up check's result over a listener on the loopback default.
let private unsealedStartCheck (accepted: bool) (env: (string * string) list) (config: ServerConfig) =
    unsealedStartCheckOn loopbackPlan accepted env config

/// Whether a run with no record may start unsealed.
let private mayStart (accepted: bool) (env: (string * string) list) (config: ServerConfig) =
    Config.ServerBinding.unsealedStart accepted (notLocal env config)

/// The start a signed start reduces to, as profile section P3.28 states it:
/// a run given no record starts unsealed only when it may, under the
/// standard profile and log-and-serve; any other run is the declared check,
/// refusing.
let private declaredStart (may: Result<unit, string>) (options: BootVerificationOptions) =
    match options.Record, may with
    | None, Ok() ->
        BootVerificationPreflight.run
            {
                options with
                    Profile = CompositionProfile.Standard
                    Policy = BootVerificationPolicy.LogAndServe
            }
            composition
        |> Async.RunSynchronously
    | _ ->
        BootVerificationPreflight.run
            {
                options with
                    Policy = BootVerificationPolicy.RefuseOnDrift
            }
            composition
        |> Async.RunSynchronously

/// Assert the start-up check refuses, naming the setting and `because`.
let private refusedNaming (because: string) (result: ConfigValidation.ValidationResult) =
    match result with
    | ConfigValidation.ValidationResult.Error message ->
        Expect.stringContains message ConfigKeys.Names.acceptUnsealedStart "the refusal names the setting"
        Expect.stringContains message because "and why this is not a developer's machine"
    | other -> failtestf "expected the start-up check to refuse (an error, never a warning), got %A" other

// ─── Tests ───────────────────────────────────────────────────────────

let tests =
    testList "BootVerificationPreflight" [

        // ─── Canonical form ──────────────────────────────────────────

        testList "composition canonical form" [
            test "the same composition canonicalises identically however its entries were ordered" {
                let shuffled =
                    CompositionManifest.build
                        [ CompositionManifest.moduleEntry ("Reports", ComponentId.ofModule "reports") ]
                        [
                            CompositionManifest.companionImplEntry "IAuditSink" "ledger"
                            CompositionManifest.companionSlotEntry "IBlobStorage"
                        ]
                        [ CompositionManifest.dataTypeEntry "sales" ] [
                            CompositionManifest.toolEntry "reports.summarise"
                        ] [
                            CompositionManifest.knob "RateLimiter" "NoRateLimiter"
                            CompositionManifest.knob "ProcessProfile" "AllInOne"
                        ]

                Expect.equal
                    (BootVerificationPreflight.compositionCanonicalForm shuffled)
                    (BootVerificationPreflight.compositionCanonicalForm composition)
                    "accumulator walk order is an artefact of the composition root and must not reach the canonical form"
            }

            test "a composition that gained a module canonicalises differently" {
                let widened = {
                    composition with
                        Modules =
                            composition.Modules
                            @ [ CompositionManifest.moduleEntry ("Extra", ComponentId.ofModule "extra") ]
                }

                Expect.notEqual
                    (BootVerificationPreflight.compositionCanonicalForm widened)
                    (BootVerificationPreflight.compositionCanonicalForm composition)
                    "a canonical form that dropped the module set would pass every same-inputs test and catch nothing"
            }

            test "a composition whose knob value moved canonicalises differently" {
                let flipped = {
                    composition with
                        ConfigKnobs = [
                            CompositionManifest.knob "ProcessProfile" "AllInOne"
                            CompositionManifest.knob "RateLimiter" "InMemoryRateLimiter"
                        ]
                }

                Expect.notEqual
                    (BootVerificationPreflight.compositionCanonicalForm flipped)
                    (BootVerificationPreflight.compositionCanonicalForm composition)
                    "config knobs shape what gets composed, so they are covered"
            }

            test "the framing is injective across a field boundary" {
                let a = {
                    composition with
                        ConfigKnobs = [ CompositionManifest.knob "ab" "c" ]
                }

                let b = {
                    composition with
                        ConfigKnobs = [ CompositionManifest.knob "a" "bc" ]
                }

                Expect.notEqual
                    (BootVerificationPreflight.compositionCanonicalForm a)
                    (BootVerificationPreflight.compositionCanonicalForm b)
                    "without length framing these two concatenate to the same text"
            }

            test "a binding over a different record canonicalises differently" {
                let one = BootVerificationPreflight.bindingFor baseRecord composition

                let two =
                    BootVerificationPreflight.bindingFor
                        {
                            baseRecord with
                                DeployId = "deploy-2"
                        }
                        composition

                Expect.notEqual
                    (BootVerificationPreflight.bindingCanonicalForm one)
                    (BootVerificationPreflight.bindingCanonicalForm two)
                    "the record digest is what ties a binding to its deploy, so it is covered by the seal"
            }
        ]

        // ─── Comparison ──────────────────────────────────────────────

        testList "compare" [
            test "identical compositions report no drift" {
                Expect.isEmpty
                    (BootVerificationPreflight.compare composition composition)
                    "a comparison that found drift in a composition against itself would be measuring nothing"
            }

            test "an added component is reported, naming its kind and id" {
                let observed = {
                    composition with
                        CompanionSlots =
                            composition.CompanionSlots
                            @ [ CompositionManifest.companionImplEntry "IAuditSink" "shadow" ]
                }

                let drift = BootVerificationPreflight.compare composition observed

                Expect.equal drift.Length 1 "exactly one difference"

                let rendered = CompositionDrift.describe drift.Head

                Expect.stringContains rendered "shadow" "the finding names the component that appeared"
            }

            test "a removed component is reported" {
                let observed = { composition with Tools = [] }
                let drift = BootVerificationPreflight.compare composition observed

                Expect.equal drift.Length 1 "exactly one difference"

                Expect.stringContains
                    (CompositionDrift.describe drift.Head)
                    "reports.summarise"
                    "the finding names the component that vanished"
            }

            test "a knob whose value moved is reported with both sides" {
                let observed = {
                    composition with
                        ConfigKnobs = [
                            CompositionManifest.knob "ProcessProfile" "WebOnly"
                            CompositionManifest.knob "RateLimiter" "NoRateLimiter"
                        ]
                }

                let drift = BootVerificationPreflight.compare composition observed
                let rendered = drift |> List.map CompositionDrift.describe |> String.concat " | "

                Expect.stringContains rendered "AllInOne" "the recorded value is named"
                Expect.stringContains rendered "WebOnly" "the observed value is named"
            }

            test "every difference is reported, not just the first" {
                let observed = {
                    composition with
                        Modules = []
                        Tools = []
                        ConfigKnobs = []
                }

                let drift = BootVerificationPreflight.compare composition observed

                Expect.isGreaterThan
                    drift.Length
                    3
                    "an operator holding a drifted deployment wants the whole list in one boot"
            }

            test "a null list on the read path is coerced, not faulted on" {
                let observed = {
                    composition with
                        Metrics = Unchecked.defaultof<ComponentEntry list>
                }

                Expect.isEmpty
                    (BootVerificationPreflight.compare composition observed)
                    "a binding round-tripped through a serialiser predating a list deserialises it as null"
            }
        ]

        // ─── The canonical-method flip ───────────────────
        //
        // Two claims, and the whole phase turns on them being probed in
        // BOTH directions rather than only the one that would pass:
        //
        //   * A flip between two RECORDED boots is drift. Probed because
        //     this comparison silently returned "verified" across exactly
        //     this move until now.
        //   * The legacy→recorded transition boot is NOT drift. Probed
        //     because the naive fix — putting the selector in the metric
        //     entry's unused `Impl` slot — passes the first probe and
        //     fails this one, drifting every already-sealed deployment the
        //     moment it upgrades.

        testList "canonical-method visibility (Phase 694)" [
            test "a manifest predating the field is silent about selectors, and says so rather than claiming none" {
                Expect.isFalse
                    (CompositionManifest.recordsCanonicalMethods (asLegacy (grounded (Some "computed:rollup:1"))))
                    "an absent schema field reads as the pre-694 schema, never as version zero"

                Expect.isTrue
                    (CompositionManifest.recordsCanonicalMethods (grounded None))
                    "a manifest this binary projected records selectors even when no metric declares one — that is a claim a legacy manifest cannot make"
            }

            test "a legacy manifest canonicalises to its pre-694 bytes, so an already-minted seal still verifies" {
                let legacy = asLegacy (grounded (Some "computed:rollup:1"))
                let form = BootVerificationPreflight.compositionCanonicalForm legacy

                Expect.isFalse
                    (form.Contains BootVerificationPreflight.CanonicalMethodFramingVersion)
                    "the canonical-method block is not emitted for a manifest too old to carry it — emitting even a zero length would change every existing binding's canonical form and break its genuine seal"

                // And the gate is real rather than vacuous: the same
                // composition recorded at the current schema DOES carry the
                // block.
                let currentForm = BootVerificationPreflight.compositionCanonicalForm (grounded None)

                Expect.isTrue
                    (currentForm.Contains BootVerificationPreflight.CanonicalMethodFramingVersion)
                    "a manifest at the current schema emits the block"

                // End-to-end: a binding sealed over a legacy composition
                // verifies. This is the property the gate exists for, and
                // the only one an operator experiences.
                let sealedRecord, sealedBinding = sealPair baseRecord legacy

                let options =
                    optionsFor
                        CompositionProfile.Standard
                        BootVerificationPolicy.LogAndServe
                        (Some sealedRecord)
                        (Some sealedBinding)
                        (NoOpAuditLog())

                match verdictOf options legacy with
                | BootVerificationVerdict.VerificationFailed(failures, findings) ->
                    failtestf "a legacy binding's own seal stopped verifying: %A / %A" failures findings
                | _ -> ()
            }

            test "a flip between two recorded boots is drift, naming the metric and both selectors" {
                let recorded = grounded (Some "computed:rollup:1")
                let observed = grounded (Some "computed:rollup:2")

                let drift = BootVerificationPreflight.compare recorded observed

                Expect.equal drift.Length 1 "the selector moved and nothing else did"

                let rendered = CompositionDrift.describe drift.Head

                Expect.stringContains rendered "revenue" "the finding names the metric"
                Expect.stringContains rendered "computed:rollup:1" "and the recorded selector"
                Expect.stringContains rendered "computed:rollup:2" "and the observed one"
            }

            test "a first declaration and a withdrawal are each drift between recorded boots" {
                let declaredDrift =
                    BootVerificationPreflight.compare (grounded None) (grounded (Some "computed:rollup:1"))

                Expect.equal
                    declaredDrift.Length
                    1
                    "declaring a canonical method changes what a method-less query returns"

                Expect.stringContains
                    (CompositionDrift.describe declaredDrift.Head)
                    "computed:rollup:1"
                    "the finding names the newly declared selector"

                let withdrawnDrift =
                    BootVerificationPreflight.compare (grounded (Some "computed:rollup:1")) (grounded None)

                Expect.equal withdrawnDrift.Length 1 "and so does withdrawing one"

                Expect.stringContains
                    (CompositionDrift.describe withdrawnDrift.Head)
                    "computed:rollup:1"
                    "the finding names the selector that is gone"
            }

            test "identical recorded selectors report no drift" {
                Expect.isEmpty
                    (BootVerificationPreflight.compare
                        (grounded (Some "computed:rollup:1"))
                        (grounded (Some "computed:rollup:1")))
                    "a comparison that flagged an unmoved selector would be measuring nothing"
            }

            test "the legacy to recorded transition reports NO drift, and is reported as unrecorded instead" {
                let recorded = asLegacy (grounded (Some "computed:rollup:1"))
                let observed = grounded (Some "computed:rollup:2")

                Expect.isEmpty
                    (BootVerificationPreflight.compare recorded observed)
                    "an upgrade is not a drift: the binding never recorded the selector, so it cannot be evidence that this one is different"

                let unrecorded = BootVerificationPreflight.unrecorded recorded observed

                Expect.equal unrecorded.Length 1 "and the fact that it could not be compared is not dropped"

                let rendered = CompositionUnrecorded.describe unrecorded.Head

                Expect.stringContains rendered "revenue" "naming the metric"
                Expect.stringContains rendered "computed:rollup:2" "and what is live"
            }

            test "unrecorded is empty once the binding records selectors, so a re-seal closes it for good" {
                Expect.isEmpty
                    (BootVerificationPreflight.unrecorded
                        (grounded (Some "computed:rollup:1"))
                        (grounded (Some "computed:rollup:2")))
                    "a binding at the current schema is never silent — its disagreement is drift, which is the other list"
            }

            test "a grounding-free composition under a legacy binding is Verified, not qualified" {
                let legacy = asLegacy composition
                let sealedRecord, sealedBinding = sealPair baseRecord legacy

                let options =
                    optionsFor
                        CompositionProfile.Standard
                        BootVerificationPolicy.LogAndServe
                        (Some sealedRecord)
                        (Some sealedBinding)
                        (NoOpAuditLog())

                Expect.equal
                    (verdictOf options composition)
                    BootVerificationVerdict.Verified
                    "with no metric on either side no selector can exist to be silent about — a provable statement, not a hedge, and a caveat every deployment saw would be one nobody read"
            }

            test "the transition boot is VerifiedUnrecorded — affirmative, and not a match" {
                let legacy = asLegacy (grounded (Some "computed:rollup:1"))
                let observed = grounded (Some "computed:rollup:2")
                let sealedRecord, sealedBinding = sealPair baseRecord legacy

                let options =
                    optionsFor
                        CompositionProfile.Standard
                        BootVerificationPolicy.LogAndServe
                        (Some sealedRecord)
                        (Some sealedBinding)
                        (NoOpAuditLog())

                let verdict = verdictOf options observed

                match verdict with
                | BootVerificationVerdict.VerifiedUnrecorded items ->
                    Expect.equal items.Length 1 "the one declaration that could not be compared"
                | other -> failtestf "expected VerifiedUnrecorded, got %A" other

                Expect.equal (BootVerificationVerdict.label verdict) "verified-unrecorded" "its own label"

                Expect.isTrue
                    (BootVerificationVerdict.isAffirmative verdict)
                    "affirmative: an old binding is not a drifted deployment, and an upgrade must not cost a refuse-on-drift deployment an outage"

                Expect.isFalse
                    (BootVerificationVerdict.isFullyCompared verdict)
                    "and NOT a full comparison — the whole point is that the preflight does not claim to have checked what it did not check"

                Expect.stringContains
                    (BootVerificationVerdict.findings verdict |> String.concat " | ")
                    "revenue"
                    "the finding names the metric"
            }

            test "under refuse-on-drift the transition boot serves and the flip does not" {
                let observed = grounded (Some "computed:rollup:2")

                let runWith (recordedComposition: CompositionManifest) =
                    let sealedRecord, sealedBinding = sealPair baseRecord recordedComposition

                    let options =
                        optionsFor
                            CompositionProfile.Verified
                            BootVerificationPolicy.RefuseOnDrift
                            (Some sealedRecord)
                            (Some sealedBinding)
                            (NoOpAuditLog())

                    BootVerificationPreflight.run options observed |> Async.RunSynchronously

                match runWith (asLegacy (grounded (Some "computed:rollup:1"))) with
                | Ok result -> Expect.isFalse result.RefusedStart "the transition boot serves"
                | Error result -> failtestf "the upgrade refused the start: %A" result.Verdict

                match runWith (grounded (Some "computed:rollup:1")) with
                | Error result ->
                    Expect.isTrue result.RefusedStart "a flip between two recorded boots refuses"

                    Expect.stringContains
                        (BootVerificationVerdict.findings result.Verdict |> String.concat " | ")
                        "computed:rollup:2"
                        "naming what it is running"
                | Ok result -> failtestf "the flip was allowed to serve: %A" result.Verdict
            }
        ]

        testList "seal-relevant config keys" [
            test "a schema-4 manifest re-canonicalises to the bytes it was sealed over" {
                let legacy = asSchema4 (planned basePlan)
                let form = BootVerificationPreflight.compositionCanonicalForm legacy

                Expect.equal
                    form
                    PreRecordedConfigKeyCanonicalForm
                    "the schema-4 bytes are where the binary before the config-key block put them"

                Expect.isFalse
                    (form.Contains BootVerificationPreflight.ConfigKeyFramingVersion)
                    "no config-key block is framed for a manifest too old to carry one"

                Expect.isTrue
                    ((BootVerificationPreflight.compositionCanonicalForm (planned basePlan)).Contains
                        BootVerificationPreflight.ConfigKeyFramingVersion)
                    "and the gate is real: the current projection of the same composition frames the block"
            }

            test "a manifest this binary projects records every seal-relevant key and no other" {
                let manifest = planned basePlan
                Expect.isTrue (CompositionManifest.recordsConfigKeys manifest) "it speaks about the configuration"

                let recorded =
                    CompositionManifest.sealedConfigKeys manifest |> List.map _.Name |> Set.ofList

                let sealable =
                    ConfigKeys.keys
                    |> List.filter (fun k ->
                        match k.Seal with
                        | ConfigKeys.SealPosture.Unsealed _ -> false
                        | _ -> true)
                    |> List.map _.EnvVar
                    |> Set.ofList

                Expect.equal recorded sealable "the block is the projection over the seal-relevant keys"
                Expect.isFalse (recorded.Contains ConfigKeys.Names.logLevel) "an unsealed key is left out"
            }

            test "the seal reports drift on a change to any seal-relevant key" {
                let unset = stating Map.empty composition

                for key in ConfigKeys.keys do
                    let changed =
                        match key.Kind with
                        | ConfigKeys.ConfigKeyKind.BoolKey(_, Some true) -> "false"
                        | ConfigKeys.ConfigKeyKind.BoolKey _ -> "true"
                        | ConfigKeys.ConfigKeyKind.EnumKey(choices, _, defaultToken) ->
                            choices |> List.find (fun c -> Some c <> defaultToken)
                        | ConfigKeys.ConfigKeyKind.IntKey _ -> "4242"
                        | ConfigKeys.ConfigKeyKind.StringKey _ -> "a-value"

                    let set = stating (Map.ofList [ key.EnvVar, changed ]) composition
                    let drift = BootVerificationPreflight.compare unset set

                    match key.Seal with
                    | ConfigKeys.SealPosture.Unsealed _ -> Expect.isEmpty drift (sprintf "%s is not sealed" key.EnvVar)
                    | _ ->
                        Expect.isNonEmpty drift (sprintf "a change to %s must be drift" key.EnvVar)

                        Expect.notEqual
                            (BootVerificationPreflight.compositionCanonicalForm set)
                            (BootVerificationPreflight.compositionCanonicalForm unset)
                            (sprintf "a change to %s must move the sealed bytes" key.EnvVar)
            }

            test "a secret seals as set or unset, never as its value" {
                let secret = ConfigKeys.key ConfigKeys.Names.secretsMasterKey

                let set =
                    stating (Map.ofList [ secret.EnvVar, "c2VjcmV0LWtleS1ieXRlcw==" ]) composition

                let rendered = BootVerificationPreflight.compositionCanonicalForm set

                Expect.isFalse
                    (rendered.Contains "c2VjcmV0LWtleS1ieXRlcw==")
                    "the credential is not in the sealed bytes"

                Expect.equal
                    (BootVerificationPreflight.compare (stating Map.empty composition) set)
                    [ ConfigKeyChanged(secret.EnvVar, "unset", "set") ]
                    "provisioning the master key is a change of posture, reported as one"
            }

            test "writing a key's default out, or another spelling of the same value, is not drift" {
                let unset = stating Map.empty composition

                let restated =
                    stating
                        (Map.ofList [
                            ConfigKeys.Names.requireHttps, "No"
                            ConfigKeys.Names.webhooks, "DISABLED"
                            ConfigKeys.Names.replicaCount, "1"
                        ])
                        composition

                Expect.isEmpty (BootVerificationPreflight.compare unset restated) "the deployment states the same thing"
            }

            test "against a binding sealed before the block, the keys are unrecorded, not drift" {
                let current =
                    stating (Map.ofList [ ConfigKeys.Names.requireHttps, "true" ]) composition

                let legacy = asSchema4 (stating Map.empty composition)

                Expect.isEmpty (BootVerificationPreflight.compare legacy current) "nothing is reported as changed"

                match BootVerificationPreflight.unrecorded legacy current with
                | [ ConfigKeysUnrecorded keys ] ->
                    Expect.contains keys ConfigKeys.Names.requireHttps "the configuration is named as unrecorded"
                | other -> failtestf "expected one config-keys item, got %A" other
            }
        ]

        testList "contribution plan" [
            test "a manifest this binary projects records the plan, in plan order" {
                let manifest = planned basePlan

                Expect.equal manifest.SchemaVersion CompositionManifest.SchemaVersion "stamped at the current schema"
                Expect.isTrue (CompositionManifest.recordsPlan manifest) "it speaks about the plan"

                Expect.equal
                    (CompositionManifest.plan manifest)
                    [
                        {
                            Owner = ordersOwner
                            Kind = "service"
                            Requires = []
                            Provides = [ "IOrderStore" ]
                        }
                        {
                            Owner = ledgerOwner
                            Kind = "routes"
                            Requires = [ "IOrderStore" ]
                            Provides = []
                        }
                    ]
                    "one entry per contribution: owner, kind label, seams"

                Expect.isFalse
                    (CompositionManifest.recordsPlan (asSchema3 manifest))
                    "a schema-3 manifest never carried the plan"

                Expect.isEmpty (CompositionManifest.plan (asSchema3 manifest)) "and its null plan reads as empty"
            }

            test "a schema-3 manifest re-canonicalises to the bytes it was sealed over" {
                let legacy = asSchema3 (planned basePlan)
                let form = BootVerificationPreflight.compositionCanonicalForm legacy

                Expect.equal
                    form
                    PreRecordedPlanCanonicalForm
                    "the schema-3 bytes are where the binary before the plan put them"

                Expect.isFalse
                    (form.Contains BootVerificationPreflight.PlanFramingVersion)
                    "no plan block is framed for a manifest too old to carry one"

                Expect.isTrue
                    ((BootVerificationPreflight.compositionCanonicalForm (planned basePlan)).Contains
                        BootVerificationPreflight.PlanFramingVersion)
                    "and the gate is real: the schema-4 projection of the same composition frames the plan"
            }

            test "two compositions differing only in their plan seal to different bytes" {
                let before = planned basePlan
                let after = planned (basePlan @ [ Contribution.service extraOwner id ])

                Expect.equal
                    { after with Plan = before.Plan }
                    before
                    "nothing but the plan differs between the two manifests"

                Expect.notEqual
                    (BootVerificationPreflight.bindingCanonicalBytes (
                        BootVerificationPreflight.bindingFor baseRecord after
                    ))
                    (BootVerificationPreflight.bindingCanonicalBytes (
                        BootVerificationPreflight.bindingFor baseRecord before
                    ))
                    "an added contribution moves the sealed bytes"

                let swapped =
                    planned (List.rev basePlan |> List.map (fun c -> { c with Requires = []; Provides = [] }))

                let straight =
                    planned (basePlan |> List.map (fun c -> { c with Requires = []; Provides = [] }))

                Expect.notEqual
                    (BootVerificationPreflight.compositionCanonicalForm swapped)
                    (BootVerificationPreflight.compositionCanonicalForm straight)
                    "and so does the order contributions are applied in"
            }

            test "compare names an added, a removed, a changed and a moved contribution" {
                let recorded = planned basePlan
                let added = planned (basePlan @ [ Contribution.service extraOwner id ])

                Expect.equal
                    (BootVerificationPreflight.compare recorded added)
                    [ ContributionAdded(3, "module:extra", "service") ]
                    "the added contribution, by position, owner and kind"

                Expect.equal
                    (BootVerificationPreflight.compare added recorded)
                    [ ContributionRemoved(3, "module:extra", "service") ]
                    "and its removal"

                let reseamed =
                    planned [ basePlan[0] |> Contribution.provides [ SeamId "IOrderAudit" ]; basePlan[1] ]

                match BootVerificationPreflight.compare recorded reseamed with
                | [ ContributionChanged(1, "module:orders", "service", was, now) as finding ] ->
                    Expect.stringContains now "IOrderAudit" "the observed seams name the new one"
                    Expect.isFalse (was.Contains "IOrderAudit") "the recorded seams do not"

                    Expect.stringContains
                        (CompositionDrift.describe finding)
                        "module:orders"
                        "the finding names the owner"
                | other -> failtestf "expected one ContributionChanged, got %A" other

                let bare = basePlan |> List.map (fun c -> { c with Requires = []; Provides = [] })

                match BootVerificationPreflight.compare (planned bare) (planned (List.rev bare)) with
                | [ ContributionMoved(_, _, recordedAt, observedAt) ] ->
                    Expect.notEqual recordedAt observedAt "a reorder is reported as a move between positions"
                | other -> failtestf "expected one ContributionMoved, got %A" other

                Expect.isEmpty
                    (BootVerificationPreflight.compare recorded (planned basePlan))
                    "an unmoved plan is no drift"
            }

            test "a schema-3 recording is silent on the plan: no drift, and the plan is named as unrecorded" {
                let recorded = asSchema3 (planned basePlan)
                let observed = planned (basePlan @ [ Contribution.service extraOwner id ])

                Expect.isEmpty
                    (BootVerificationPreflight.compare recorded observed)
                    "the binding never recorded the plan, so it is not evidence the plan moved"

                // A schema-3 binding is silent on the config keys as well; this
                // test is about the plan.
                let planItems =
                    BootVerificationPreflight.unrecorded recorded observed
                    |> List.filter (function
                        | ContributionPlanUnrecorded _ -> true
                        | _ -> false)

                match planItems with
                | [ ContributionPlanUnrecorded entries as item ] ->
                    Expect.equal
                        entries
                        [
                            "service by module:orders"
                            "routes by module:ledger"
                            "service by module:extra"
                        ]
                        "every running contribution, in plan order"

                    Expect.equal (CompositionUnrecorded.code item) "contribution-plan-unrecorded" "its own code"
                | other -> failtestf "expected the plan to be unrecorded, got %A" other

                Expect.isEmpty
                    (BootVerificationPreflight.unrecorded (planned basePlan) observed)
                    "a schema-4 binding is never silent on the plan"

                Expect.isEmpty
                    (BootVerificationPreflight.unrecorded (asSchema3 composition) composition)
                    "and an empty running plan has nothing to be silent about"
            }

            test "a binding sealed at schema 3 still verifies, qualified by the unrecorded plan" {
                let observed = planned basePlan
                let sealedRecord, sealedBinding = sealPair baseRecord (asSchema3 observed)

                let options =
                    optionsFor
                        CompositionProfile.Standard
                        BootVerificationPolicy.RefuseOnDrift
                        (Some sealedRecord)
                        (Some sealedBinding)
                        (NoOpAuditLog())

                match verdictOf options observed with
                | BootVerificationVerdict.VerifiedUnrecorded [ ContributionPlanUnrecorded _
                                                               ConfigKeysUnrecorded _
                                                               PipelineUnrecorded _ ] -> ()
                | other ->
                    failtestf
                        "expected VerifiedUnrecorded naming the plan, the config keys and the pipeline, got %A"
                        other
            }
        ]

        // ─── The preflight, both directions ──────────────────────────

        testList "verify" [
            test "an honest deployment verifies" {
                let sealedRecord, sealedBinding = sealPair baseRecord composition

                let options =
                    optionsFor
                        CompositionProfile.Standard
                        BootVerificationPolicy.LogAndServe
                        (Some sealedRecord)
                        (Some sealedBinding)
                        (NoOpAuditLog())

                Expect.equal
                    (verdictOf options composition)
                    BootVerificationVerdict.Verified
                    "the running composition IS the one the sealed record covers"
            }

            test "a composition that gained a module is Drifted, naming the module" {
                let sealedRecord, sealedBinding = sealPair baseRecord composition

                let observed = {
                    composition with
                        Modules =
                            composition.Modules
                            @ [ CompositionManifest.moduleEntry ("Payouts", ComponentId.ofModule "payouts") ]
                }

                let options =
                    optionsFor
                        CompositionProfile.Standard
                        BootVerificationPolicy.LogAndServe
                        (Some sealedRecord)
                        (Some sealedBinding)
                        (NoOpAuditLog())

                match verdictOf options observed with
                | BootVerificationVerdict.Drifted drift ->
                    let rendered = drift |> List.map CompositionDrift.describe |> String.concat " | "

                    Expect.stringContains rendered "payouts" "the verdict names what moved"
                | other -> failtestf "expected Drifted, got %A" other
            }

            test "a record edited after sealing does not verify" {
                let sealedRecord, sealedBinding = sealPair baseRecord composition

                let tampered = {
                    sealedRecord with
                        Record = {
                            sealedRecord.Record with
                                TenantId = "tenant-elsewhere"
                        }
                }

                let options =
                    optionsFor
                        CompositionProfile.Standard
                        BootVerificationPolicy.LogAndServe
                        (Some tampered)
                        (Some sealedBinding)
                        (NoOpAuditLog())

                match verdictOf options composition with
                | BootVerificationVerdict.VerificationFailed(failures, _) ->
                    Expect.isNonEmpty failures "the seal no longer covers the record"
                | other -> failtestf "expected VerificationFailed, got %A" other
            }

            test "a binding minted for another deploy is refused, naming the mismatch" {
                let sealedRecord, _ = sealPair baseRecord composition

                let _, foreignBinding =
                    sealPair
                        {
                            baseRecord with
                                DeployId = "deploy-elsewhere"
                        }
                        composition

                let options =
                    optionsFor
                        CompositionProfile.Standard
                        BootVerificationPolicy.LogAndServe
                        (Some sealedRecord)
                        (Some foreignBinding)
                        (NoOpAuditLog())

                match verdictOf options composition with
                | BootVerificationVerdict.VerificationFailed(_, bindingFindings) ->
                    let rendered = String.concat " | " bindingFindings

                    Expect.stringContains
                        rendered
                        "different deploy record"
                        "both seals are individually genuine — the pairing is what fails"
                | other -> failtestf "expected VerificationFailed, got %A" other
            }

            test "a binding edited after sealing does not verify" {
                let sealedRecord, sealedBinding = sealPair baseRecord composition

                let tampered = {
                    sealedBinding with
                        Binding = {
                            sealedBinding.Binding with
                                Composition = { composition with Tools = [] }
                        }
                }

                let options =
                    optionsFor
                        CompositionProfile.Standard
                        BootVerificationPolicy.LogAndServe
                        (Some sealedRecord)
                        (Some tampered)
                        (NoOpAuditLog())

                match verdictOf options composition with
                | BootVerificationVerdict.VerificationFailed(_, bindingFindings) ->
                    Expect.isNonEmpty bindingFindings "editing the recorded composition breaks its own seal"
                | other -> failtestf "expected VerificationFailed, got %A" other
            }

            test "a recorded artifact that no longer matches its digest is reported by file" {
                use rootDir = TempDir.create "657"
                let root = rootDir.Path

                let artifact = Path.Combine(root, "app.dll")
                File.WriteAllText(artifact, "honest bytes")

                let provenance =
                    DeployProvenance.withArtifacts (DeployRecords.artifactsUnder root) DeployProvenance.none

                let record = DeployRecord.create "deploy-1" "tenant-1" "build-1" manifest provenance

                let sealedRecord, sealedBinding = sealPair record composition

                File.WriteAllText(artifact, "swapped bytes")

                let options = {
                    optionsFor
                        CompositionProfile.Standard
                        BootVerificationPolicy.LogAndServe
                        (Some sealedRecord)
                        (Some sealedBinding)
                        (NoOpAuditLog()) with
                        Locate = DeployRecords.locateUnder root
                }

                match verdictOf options composition with
                | BootVerificationVerdict.VerificationFailed(failures, _) ->
                    let rendered =
                        failures
                        |> List.map DeployRecords.DeployRecordVerificationFailure.describe
                        |> String.concat " | "

                    Expect.stringContains rendered "app.dll" "the finding an operator acts on names the file"
                | other -> failtestf "expected VerificationFailed, got %A" other
            }

            test "no sealed record is Unsealed, not a failure" {
                let options =
                    optionsFor CompositionProfile.Standard BootVerificationPolicy.LogAndServe None None (NoOpAuditLog())

                match verdictOf options composition with
                | BootVerificationVerdict.Unsealed reason ->
                    Expect.stringContains reason "sealed deploy record" "the reason says what was absent"
                | other -> failtestf "expected Unsealed, got %A" other
            }

            test "a sealed record with no composition binding is Unsealed" {
                let sealedRecord, _ = sealPair baseRecord composition

                let options =
                    optionsFor
                        CompositionProfile.Standard
                        BootVerificationPolicy.LogAndServe
                        (Some sealedRecord)
                        None
                        (NoOpAuditLog())

                match verdictOf options composition with
                | BootVerificationVerdict.Unsealed _ -> ()
                | other -> failtestf "expected Unsealed, got %A" other
            }
        ]

        // ─── Policy + profile ────────────────────────────────────────

        testList "policy" [
            test "the log-and-serve default serves a drifted composition (GP 11)" {
                let sealedRecord, sealedBinding = sealPair baseRecord composition
                let observed = { composition with Tools = [] }

                let options =
                    optionsFor
                        CompositionProfile.Standard
                        BootVerificationPolicy.LogAndServe
                        (Some sealedRecord)
                        (Some sealedBinding)
                        (NoOpAuditLog())

                match BootVerificationPreflight.run options observed |> Async.RunSynchronously with
                | Ok result ->
                    Expect.isFalse result.RefusedStart "an existing deployment adopting the check changes no behaviour"

                    Expect.equal
                        (BootVerificationVerdict.label result.Verdict)
                        "drifted"
                        "it still says what it found — it just does not act on it"
                | Error _ -> failtest "log-and-serve must serve"
            }

            test "refuse-on-drift refuses a drifted composition without the whole profile" {
                let sealedRecord, sealedBinding = sealPair baseRecord composition
                let observed = { composition with Tools = [] }

                let options =
                    optionsFor
                        CompositionProfile.Standard
                        BootVerificationPolicy.RefuseOnDrift
                        (Some sealedRecord)
                        (Some sealedBinding)
                        (NoOpAuditLog())

                match BootVerificationPreflight.run options observed |> Async.RunSynchronously with
                | Error result -> Expect.isTrue result.RefusedStart "the policy is adoptable on its own"
                | Ok _ -> failtest "refuse-on-drift must refuse"
            }

            test "the verified profile overrides a log-and-serve policy" {
                let sealedRecord, sealedBinding = sealPair baseRecord composition
                let observed = { composition with Tools = [] }

                let options =
                    optionsFor
                        CompositionProfile.Verified
                        BootVerificationPolicy.LogAndServe
                        (Some sealedRecord)
                        (Some sealedBinding)
                        (NoOpAuditLog())

                match BootVerificationPreflight.run options observed |> Async.RunSynchronously with
                | Error result ->
                    Expect.equal
                        result.Policy
                        BootVerificationPolicy.RefuseOnDrift
                        "a profile that could be configured back to serving on drift would not be a profile"
                | Ok _ -> failtest "the verified profile must refuse a drifted composition"
            }

            test "the verified profile refuses an unsealed deployment" {
                let options =
                    optionsFor CompositionProfile.Verified BootVerificationPolicy.LogAndServe None None (NoOpAuditLog())

                match BootVerificationPreflight.run options composition |> Async.RunSynchronously with
                | Error result ->
                    Expect.equal (BootVerificationVerdict.label result.Verdict) "unsealed" "and says which of the two"
                | Ok _ -> failtest "an unsealed composition cannot serve under the verified profile"
            }

            test "the verified profile serves an in-envelope composition" {
                let sealedRecord, sealedBinding = sealPair baseRecord composition

                let options =
                    optionsFor
                        CompositionProfile.Verified
                        BootVerificationPolicy.LogAndServe
                        (Some sealedRecord)
                        (Some sealedBinding)
                        (NoOpAuditLog())

                match BootVerificationPreflight.run options composition |> Async.RunSynchronously with
                | Ok result -> Expect.isFalse result.RefusedStart "an honest deployment is not refused"
                | Error result -> failtestf "expected a serve, got %A" result.Verdict
            }
        ]

        // ─── The audit path ──────────────────────────────────────────

        testList "audit path" [
            test "the affirmative verdict is recorded too" {
                let auditLog = TestAuditLog()
                let sealedRecord, sealedBinding = sealPair baseRecord composition

                let options =
                    optionsFor
                        CompositionProfile.Standard
                        BootVerificationPolicy.LogAndServe
                        (Some sealedRecord)
                        (Some sealedBinding)
                        ((auditLog :> IAuditLog))

                BootVerificationPreflight.run options composition
                |> Async.RunSynchronously
                |> ignore

                match auditRows auditLog with
                | [ scopeId, CompositionVerificationRecorded payload ] ->
                    Expect.equal scopeId "_platform" "a boot verdict belongs to the deployment, not a tenant"
                    Expect.equal payload.Verdict "verified" ""

                    Expect.isEmpty
                        payload.Findings
                        "absence of a row means the check did not run — a different fact from a clean one"
                | other -> failtestf "expected exactly one verification row, got %A" other
            }

            test "a refused start is recorded before the process is told to stop" {
                let auditLog = TestAuditLog()
                let sealedRecord, sealedBinding = sealPair baseRecord composition

                let options =
                    optionsFor
                        CompositionProfile.Verified
                        BootVerificationPolicy.LogAndServe
                        (Some sealedRecord)
                        (Some sealedBinding)
                        ((auditLog :> IAuditLog))

                let observed = { composition with Tools = [] }

                BootVerificationPreflight.run options observed
                |> Async.RunSynchronously
                |> ignore

                match auditRows auditLog with
                | [ _, CompositionVerificationRecorded payload ] ->
                    Expect.isTrue payload.RefusedStart "the row an incident review most needs"
                    Expect.isNonEmpty payload.Findings "and it carries what moved"
                    Expect.equal payload.Profile "verified" ""
                | other -> failtestf "expected exactly one verification row, got %A" other
            }

            test "an affirmative boot records its level and where it came from" {
                let auditLog = TestAuditLog()
                let sealedRecord, sealedBinding = sealPair baseRecord composition

                let options =
                    optionsFor
                        CompositionProfile.Standard
                        BootVerificationPolicy.LogAndServe
                        (Some sealedRecord)
                        (Some sealedBinding)
                        (auditLog :> IAuditLog)

                BootVerificationPreflight.run options composition
                |> Async.RunSynchronously
                |> ignore

                match auditRows auditLog with
                | [ _, CompositionVerificationRecorded payload ] ->
                    Expect.equal payload.Level (Some "attributed") "the level the boot is credited with"

                    Expect.equal payload.LevelProvenance (Some "declared") "the sealed record declares it"
                | other -> failtestf "expected exactly one verification row, got %A" other
            }

            test "a below-floor refusal records the observed level and names the floor" {
                let auditLog = TestAuditLog()
                let sealedRecord, sealedBinding = sealPair baseRecord composition

                let options = {
                    optionsFor
                        CompositionProfile.Verified
                        BootVerificationPolicy.LogAndServe
                        (Some sealedRecord)
                        (Some sealedBinding)
                        (auditLog :> IAuditLog) with
                        MinimumLevel = Some VerificationLevel.IsolatedSigner
                }

                BootVerificationPreflight.run options composition
                |> Async.RunSynchronously
                |> ignore

                match auditRows auditLog with
                | [ _, CompositionVerificationRecorded payload ] ->
                    Expect.isTrue payload.RefusedStart "the verified profile refuses"
                    Expect.equal payload.Level (Some "attributed") "the level actually observed, not the floor"

                    Expect.stringContains
                        (String.concat " | " payload.Findings)
                        "isolated-signer"
                        "the floor is on the row beside it"
                | other -> failtestf "expected exactly one verification row, got %A" other
            }

            test "a sealless row omits both level fields, and a row written before them decodes with both None" {
                let sealless: CompositionVerificationRecordedPayload = {
                    Verdict = "unsealed"
                    Profile = "standard"
                    Policy = "log-and-serve"
                    RefusedStart = false
                    Findings = []
                    Summary = "unsealed"
                    Level = None
                    LevelProvenance = None
                    OccurredAt = DateTimeOffset.UnixEpoch
                }

                let row = CompositionVerificationRecorded sealless
                let json = AuditLog.serialiseAuditEvent row

                Expect.isFalse (json.Contains "Level") "no level field is written when none was read"

                Expect.equal
                    (AuditLog.tryDecodeAuditEvent "CompositionVerificationRecorded" json)
                    (Ok row)
                    "and the row decodes unchanged"

                let withLevel = {
                    sealless with
                        Level = Some "attributed"
                        LevelProvenance = Some "declared"
                }

                let leveled = CompositionVerificationRecorded withLevel

                Expect.equal
                    (AuditLog.tryDecodeAuditEvent
                        "CompositionVerificationRecorded"
                        (AuditLog.serialiseAuditEvent leveled))
                    (Ok leveled)
                    "a row with a level round-trips"

                let archived =
                    System.Text.Json.JsonSerializer.Serialize(leveled, AuditLog.AuditEventJson.options)

                Expect.isFalse (archived.Contains "Level" |> not) "the archive form carries the level"

                Expect.isFalse
                    ((System.Text.Json.JsonSerializer.Serialize(row, AuditLog.AuditEventJson.options)).Contains "Level")
                    "and omits it when there is none"

                let atRest =
                    "{\"Verdict\":\"verified\",\"Profile\":\"standard\",\"Policy\":\"log-and-serve\",\"RefusedStart\":false,\"Findings\":[],\"Summary\":\"s\",\"OccurredAt\":\"1970-01-01T00:00:00+00:00\"}"

                match AuditLog.tryDecodeAuditEvent "CompositionVerificationRecorded" atRest with
                | Ok(CompositionVerificationRecorded payload) ->
                    Expect.equal payload.Level None "a pre-1034 row has no level"
                    Expect.equal payload.LevelProvenance None "and no provenance"
                | other -> failtestf "expected a decoded verification row, got %A" other
            }

            test "no audit log composed records nothing and still decides" {
                let options =
                    optionsFor CompositionProfile.Standard BootVerificationPolicy.LogAndServe None None (NoOpAuditLog())

                match BootVerificationPreflight.run options composition |> Async.RunSynchronously with
                | Ok _ -> ()
                | Error _ -> failtest "a deployment with no audit log composed still serves under the default"
            }
        ]

        // ─── The mandatory capability gate ───────────────────────────

        testList "mandatory capability gate" [
            test "standard with no signature leaves the gate disabled (GP 11)" {
                match VerifiedCompositionProfile.resolveGate CompositionProfile.Standard ignore None with
                | Ok gate ->
                    Expect.equal
                        (gate.Check reportsId effecting)
                        CapabilityGateDecision.Granted
                        "the pre-657 passthrough, unchanged"
                | Error refusal -> failtestf "expected the disabled gate, got %A" refusal
            }

            test "the verified profile refuses a composition that declared no envelopes" {
                match VerifiedCompositionProfile.resolveGate CompositionProfile.Verified ignore None with
                | Error CapabilityGateUndeclared ->
                    Expect.stringContains
                        (CompositionProfileRefusal.describe CapabilityGateUndeclared)
                        "CapabilitySignature"
                        "the refusal names what to supply"
                | other ->
                    failtestf
                        "a mandatory gate with nothing to check against would grant everything while presenting as enforcement: %A"
                        other
            }

            test "the verified profile grants an access inside the declared envelope" {
                let declared: CapabilitySignature = Map.ofList [ reportsId, effecting ]

                match VerifiedCompositionProfile.resolveGate CompositionProfile.Verified ignore (Some declared) with
                | Ok gate ->
                    Expect.equal
                        (gate.Check reportsId effecting)
                        CapabilityGateDecision.Granted
                        "a module exercising exactly what it declared serves"
                | Error refusal -> failtestf "expected a gate, got %A" refusal
            }

            test "a module exceeding its declared envelope is refused, audited, with module and envelope named" {
                let auditLog = TestAuditLog()

                let gate =
                    match
                        VerifiedCompositionProfile.auditedGate
                            (auditLog :> IAuditLog)
                            "_platform"
                            CompositionProfile.Verified
                            (Some declaredPure)
                    with
                    | Ok g -> g
                    | Error refusal -> failtestf "expected a gate, got %A" refusal

                match gate.Check reportsId effecting with
                | CapabilityGateDecision.Denied denial ->
                    Expect.equal denial.Component reportsId "the refusal is fail-closed and names the component"
                | CapabilityGateDecision.Granted -> failtest "an effecting access beyond a pure declaration is refused"

                waitForRows 1 auditLog

                match auditRows auditLog with
                | [ scopeId, CompositionCapabilityRefused payload ] ->
                    Expect.equal scopeId "_platform" ""
                    Expect.stringContains payload.Component "reports" "the module is named"

                    Expect.stringContains
                        payload.Declared
                        "pure"
                        "the envelope it declared is named — a refusal nobody can attribute is noise"

                    Expect.stringContains payload.Required "effecting" "and what it attempted"
                    Expect.equal payload.Profile "verified" ""
                | other -> failtestf "expected exactly one refusal row, got %A" other
            }

            test "an undeclared component is refused by default-deny, and the refusal is audited" {
                let auditLog = TestAuditLog()

                let gate =
                    match
                        VerifiedCompositionProfile.auditedGate
                            (auditLog :> IAuditLog)
                            "_platform"
                            CompositionProfile.Verified
                            (Some Map.empty)
                    with
                    | Ok g -> g
                    | Error refusal -> failtestf "expected a gate, got %A" refusal

                match gate.Check (ComponentId.ofModule "unknown") effecting with
                | CapabilityGateDecision.Denied _ ->
                    waitForRows 1 auditLog
                    Expect.equal (auditRows auditLog).Length 1 "the deny reached the audit path"
                | CapabilityGateDecision.Granted ->
                    failtest "an undeclared component resolves to the identity, so an effecting access is denied"
            }

            test "a grant notifies the observer not at all" {
                // Deliberately a SYNCHRONOUS observer rather than the audited
                // one: `auditingObserver` schedules its write, so asserting
                // an empty audit log straight after a grant would pass
                // whether or not the observer fired. Counting the
                // synchronous call answers the question the assertion is
                // actually about.
                let denials = ResizeArray<CapabilityDenial>()
                let declared: CapabilitySignature = Map.ofList [ reportsId, effecting ]

                let gate =
                    match
                        VerifiedCompositionProfile.resolveGate CompositionProfile.Verified denials.Add (Some declared)
                    with
                    | Ok g -> g
                    | Error refusal -> failtestf "expected a gate, got %A" refusal

                gate.Check reportsId effecting |> ignore

                Expect.isEmpty denials "an audit row per permitted access would drown the refusals it exists for"

                gate.Check reportsId { effecting with Readiness = DevOnly } |> ignore

                Expect.equal denials.Count 1 "and the observer does fire when there is something to report"
            }
        ]

        // ─── The isolated-execution enforcement layer ────────────────

        testList "isolated-execution enforcement" [
            test "standard returns the dispatcher exactly as handed over (GP 13)" {
                let inner = PlainDispatcher() :> IExternalComputeDispatcher

                Expect.isTrue
                    (Object.ReferenceEquals(
                        VerifiedCompositionProfile.enforceExecutionProfile CompositionProfile.Standard inner,
                        inner
                    ))
                    "no decorator, no branch, no allocation on the path a standard deployment takes"
            }

            test "the verified profile refuses isolated work to a backend that declares no posture" {
                let inner = PlainDispatcher()

                let dispatcher =
                    VerifiedCompositionProfile.enforceExecutionProfile
                        CompositionProfile.Verified
                        (inner :> IExternalComputeDispatcher)

                let spec = ExternalWorkSpec.create "fit-model" "{}" |> ExternalWorkSpec.isolated

                match dispatcher.Submit("scope", spec) |> Async.RunSynchronously with
                | Error _ -> Expect.isEmpty inner.Submitted "the payload never leaves the process"
                | Ok _ -> failtest "an Isolated spec a backend cannot honour is refused before submission"
            }

            test "the verified profile still submits standard work" {
                let inner = PlainDispatcher()

                let dispatcher =
                    VerifiedCompositionProfile.enforceExecutionProfile
                        CompositionProfile.Verified
                        (inner :> IExternalComputeDispatcher)

                let spec = ExternalWorkSpec.create "fit-model" "{}"

                match dispatcher.Submit("scope", spec) |> Async.RunSynchronously with
                | Ok _ -> Expect.equal inner.Submitted.Length 1 "the profile constrains isolation, not throughput"
                | Error e -> failtestf "standard work must still submit: %A" e
            }

            test "verifyIsolation asks nothing under standard" {
                Expect.isOk
                    (VerifiedCompositionProfile.verifyIsolation
                        CompositionProfile.Standard
                        "b"
                        ExecutionProfile.Isolated
                        IsolationPosture.standardOnly)
                    "Phase 478's per-submission check remains the gate outside the profile"
            }

            test "verifyIsolation names every clause a backend is missing" {
                match
                    VerifiedCompositionProfile.verifyIsolation
                        CompositionProfile.Verified
                        "plain-backend"
                        ExecutionProfile.Isolated
                        IsolationPosture.standardOnly
                with
                | Error(IsolationPostureShortfall(backend, missing)) ->
                    Expect.equal backend "plain-backend" "the backend is named"
                    Expect.equal missing.Length 3 "two of three is not a weaker clean room"
                | other -> failtestf "expected a shortfall refusal, got %A" other
            }

            test "verifyIsolation accepts a backend that asserts the clauses" {
                Expect.isOk
                    (VerifiedCompositionProfile.verifyIsolation
                        CompositionProfile.Verified
                        "sandboxed"
                        ExecutionProfile.Isolated
                        (IsolationPosture.clauses "gvisor"))
                    "a declaring backend is not refused — a control nobody can satisfy is a control nobody leaves on"
            }
        ]

        // ─── A retired deployment refuses to serve ────────
        //
        // The claim is narrow and each half is probed against its own
        // opposite: a retirement that BINDS this record stops the boot
        // under the most permissive policy there is, a retirement that
        // does not bind it stops nothing and is reported as the
        // mis-presentation it is, and a deployment supplying no
        // retirement reaches exactly the verdict it reached before this
        // phase existed.

        testList "retirement" [

            test "a bound retirement retires the record and refuses the start under log-and-serve" {
                let sealedRecord, sealedBinding = sealPair baseRecord composition

                let options =
                    optionsFor
                        CompositionProfile.Standard
                        BootVerificationPolicy.LogAndServe
                        (Some sealedRecord)
                        (Some sealedBinding)
                        (NoOpAuditLog())

                let digest = baseRecord |> DeployRecords.canonicalBytes |> DeployRecords.digestBytes

                let retirement =
                    DeployRetirement.create
                        digest
                        "terminal-op-digest"
                        "head-digest"
                        7L
                        "ops@example.com"
                        "2026-08-31T09:00:00.0000000Z"
                        "engagement closed"

                // The unretired control: this exact pair verifies, so the
                // refusal below is caused by the retirement and by
                // nothing else.
                Expect.equal
                    (BootVerificationPreflight.verifyWithRetirement options None composition
                     |> Async.RunSynchronously)
                    BootVerificationVerdict.Verified
                    "without a retirement this deployment verifies — the control the refusal is measured against"

                let verdict =
                    BootVerificationPreflight.verifyWithRetirement options (Some retirement) composition
                    |> Async.RunSynchronously

                match verdict with
                | BootVerificationVerdict.Retired found ->
                    Expect.equal found retirement "the verdict carries the retirement it acted on"
                | other -> failtestf "expected a retired verdict, got %A" other

                Expect.equal (BootVerificationVerdict.label verdict) "retired" "its own label, not 'unverified'"

                Expect.isFalse
                    (BootVerificationVerdict.isAffirmative verdict)
                    "a decommissioned deployment is not an affirmative verdict"

                Expect.stringContains
                    (BootVerificationVerdict.findings verdict |> String.concat " | ")
                    "ops@example.com"
                    "the finding names who decommissioned it"

                match
                    BootVerificationPreflight.runWithRetirement options (Some retirement) composition
                    |> Async.RunSynchronously
                with
                | Error result ->
                    Expect.isTrue result.RefusedStart "log-and-serve is no grace period for a signed decommission"
                | Ok _ ->
                    failtest
                        "a retired deployment must refuse to start under EVERY policy — serving one makes the certificate a lie"
            }

            test "a retirement for a different record retires nothing and is reported as mis-presented" {
                let sealedRecord, sealedBinding = sealPair baseRecord composition

                let options =
                    optionsFor
                        CompositionProfile.Standard
                        BootVerificationPolicy.RefuseOnDrift
                        (Some sealedRecord)
                        (Some sealedBinding)
                        (NoOpAuditLog())

                let retirement =
                    DeployRetirement.create
                        "0000000000000000000000000000000000000000000000000000000000000000"
                        "terminal-op-digest"
                        "head-digest"
                        7L
                        "ops@example.com"
                        "2026-08-31T09:00:00.0000000Z"
                        "a different engagement"

                match
                    BootVerificationPreflight.verifyWithRetirement options (Some retirement) composition
                    |> Async.RunSynchronously
                with
                | BootVerificationVerdict.VerificationFailed(_, findings) ->
                    Expect.isTrue
                        (findings
                         |> List.exists (fun finding -> finding.Contains "retirement was supplied for a different"))
                        "the finding says the retirement belongs to another deploy, which is what an operator acts on"
                | BootVerificationVerdict.Retired _ ->
                    failtest
                        "a retirement naming another record must never retire this one — that is a swap the digest exists to stop"
                | other -> failtestf "expected the mis-presentation to be a binding finding, got %A" other
            }

            test "supplying no retirement leaves every verdict exactly as it was" {
                let sealedRecord, sealedBinding = sealPair baseRecord composition

                let options =
                    optionsFor
                        CompositionProfile.Standard
                        BootVerificationPolicy.LogAndServe
                        (Some sealedRecord)
                        (Some sealedBinding)
                        (NoOpAuditLog())

                let drifted = {
                    composition with
                        Modules =
                            composition.Modules
                            @ [ CompositionManifest.moduleEntry ("Extra", ComponentId.ofModule "extra") ]
                }

                // Both arms, because a delegation that only preserved the
                // happy path would be a regression nobody's green test
                // could see.
                Expect.equal
                    (verdictOf options composition)
                    (BootVerificationPreflight.verifyWithRetirement options None composition
                     |> Async.RunSynchronously)
                    "verify is verifyWithRetirement with None — the verified arm"

                Expect.equal
                    (verdictOf options drifted)
                    (BootVerificationPreflight.verifyWithRetirement options None drifted
                     |> Async.RunSynchronously)
                    "verify is verifyWithRetirement with None — the drifted arm"
            }
        ]
        // ── The verification level ───────────────────────
        //
        // Each claim is probed in both directions: the honest case passes
        // AND its twin fails, so a check that always said yes (or always
        // no) could not satisfy the list.
        testList "verification level (Phase 774)" [
            let sealRecordOnly (record: DeployRecord) : SealedDeployRecord =
                match sealer.Seal(DeployRecords.canonicalBytes record) |> Async.RunSynchronously with
                | Ok seal -> { Record = record; Seal = seal }
                | Error e -> failwithf "fixture could not seal the record: %s" e

            /// The record exactly as a pre-774 store hands it back: schema
            /// 1, and no level field at all (a deserialiser's `null`).
            let legacyRecord: DeployRecord = {
                baseRecord with
                    SchemaVersion = DeployRecord.PreLevelSchemaVersion
                    VerificationLevel = Unchecked.defaultof<VerificationLevel>
            }

            /// The canonical form the pre-774 `DeployRecord.canonicalForm`
            /// produced, framed field by field exactly as that function did.
            /// Independent of the code under test past the two sub-forms
            /// the verification level left untouched.
            let preLevelCanonicalForm (record: DeployRecord) : string =
                let builder = Text.StringBuilder()
                let frame = ProvenanceFraming.frame builder
                frame "toolup.deployrecord.v1"
                frame "1"
                frame record.DeployId
                frame record.TenantId
                frame record.BuildId
                frame (DeployRecord.manifestCanonicalForm record.Manifest)
                frame (DeployProvenance.canonicalForm record.Provenance)
                builder.ToString()

            /// An attestor that reports a fixed observation.
            let attestorObserving (observation: RuntimeObservation) : IRuntimeAttestor =
                { new IRuntimeAttestor with
                    member _.Name() = "fixed"
                    member _.Observe _ = async { return observation }
                }

            let runWith (options: BootVerificationOptions) =
                BootVerificationPreflight.run options composition |> Async.RunSynchronously

            test "a new record carries its level inside the signed bytes" {
                let attributed = DeployRecord.canonicalForm baseRecord

                let isolated =
                    baseRecord
                    |> DeployRecord.withVerificationLevel VerificationLevel.IsolatedSigner
                    |> DeployRecord.canonicalForm

                Expect.equal
                    baseRecord.SchemaVersion
                    DeployRecord.LevelSchemaVersion
                    "a new record is stamped at the level schema"

                Expect.stringContains attributed "attributed" "the level is framed into the canonical form"
                Expect.notEqual attributed isolated "two levels cannot canonicalise to the same bytes"
            }

            test "re-labelling a sealed record breaks its seal, and the boot reports no level" {
                let sealedRecord, sealedBinding = sealPair baseRecord composition

                let relabelled = {
                    sealedRecord with
                        Record =
                            sealedRecord.Record
                            |> DeployRecord.withVerificationLevel VerificationLevel.IsolatedSigner
                }

                let verdictFor record =
                    optionsFor
                        CompositionProfile.Standard
                        BootVerificationPolicy.LogAndServe
                        (Some record)
                        (Some sealedBinding)
                        (NoOpAuditLog())
                    |> runWith

                // The honest twin first: the same pair, un-relabelled, verifies.
                match verdictFor sealedRecord with
                | Ok result -> Expect.equal result.Verdict BootVerificationVerdict.Verified "the honest record verifies"
                | Error result -> failtestf "the honest record must verify, got %A" result.Verdict

                match verdictFor relabelled with
                | Ok result ->
                    match result.Verdict with
                    | BootVerificationVerdict.VerificationFailed _ -> ()
                    | other -> failtestf "a re-labelled record must fail verification, got %A" other

                    Expect.isNone result.Level "a level read off a record whose seal failed is a claim nobody made"
                | Error result -> failtestf "log-and-serve serves, got a refusal: %A" result.Verdict
            }

            test "re-labelling a record to the pre-level schema to strip its level breaks the seal too" {
                let isolated =
                    baseRecord
                    |> DeployRecord.withVerificationLevel VerificationLevel.IsolatedSigner

                let sealedRecord = sealRecordOnly isolated

                let downgraded = {
                    sealedRecord with
                        Record = {
                            isolated with
                                SchemaVersion = DeployRecord.PreLevelSchemaVersion
                        }
                }

                let verify record =
                    DeployRecords.verify sealer (fun _ -> None) None record
                    |> Async.RunSynchronously

                Expect.isOk (verify sealedRecord) "the record as sealed verifies"
                Expect.isError (verify downgraded) "the schema version is inside the signed bytes"
            }

            test "a pre-level record canonicalises to its old bytes, so its seal verifies byte for byte" {
                Expect.equal
                    (DeployRecord.canonicalForm legacyRecord)
                    (preLevelCanonicalForm legacyRecord)
                    "a schema-1 record's canonical form is exactly the pre-774 one"

                // Sealed over the PRE-774 bytes, independently framed, and
                // verified by the current code.
                let legacySeal =
                    match
                        sealer.Seal(Text.Encoding.UTF8.GetBytes(preLevelCanonicalForm legacyRecord))
                        |> Async.RunSynchronously
                    with
                    | Ok seal -> seal
                    | Error e -> failwithf "fixture could not seal: %s" e

                let sealedLegacy = {
                    Record = legacyRecord
                    Seal = legacySeal
                }

                Expect.isOk
                    (DeployRecords.verify sealer (fun _ -> None) None sealedLegacy
                     |> Async.RunSynchronously)
                    "an old seal verifies under the new code"

                let binding = BootVerificationPreflight.bindingFor legacyRecord composition

                let sealedBinding =
                    match BootVerificationPreflight.sealBinding sealer binding |> Async.RunSynchronously with
                    | Ok b -> b
                    | Error e -> failwithf "fixture could not seal the binding: %s" e

                match
                    optionsFor
                        CompositionProfile.Verified
                        BootVerificationPolicy.RefuseOnDrift
                        (Some sealedLegacy)
                        (Some sealedBinding)
                        (NoOpAuditLog())
                    |> runWith
                with
                | Ok result ->
                    Expect.equal
                        result.Verdict
                        BootVerificationVerdict.Verified
                        "an old record verifies exactly as before"

                    match result.Level with
                    | Some reading ->
                        Expect.equal reading.Level VerificationLevel.Attributed "read as Attributed"

                        Expect.equal
                            reading.Provenance
                            (VerificationLevelProvenance.InferredFromSchema DeployRecord.PreLevelSchemaVersion)
                            "and the inference is named, never presented as a declaration"

                        Expect.stringContains
                            (VerificationLevelReading.describe reading)
                            "attributed (inferred: pre-level schema)"
                            "the rendered reading says it was inferred"
                    | None -> failtest "an affirmative boot reports its level"
                | Error result -> failtestf "an old record must not refuse the start, got %A" result.Verdict
            }

            test "a pre-level record read back from JSON without the field coerces and keeps its bytes" {
                let json = ToolUp.Remoting.Json.SystemTextJson.PlatformJson.options

                let node =
                    Text.Json.Nodes.JsonNode.Parse(Text.Json.JsonSerializer.Serialize(baseRecord, json)).AsObject()

                Expect.isTrue (node.Remove "VerificationLevel") "the probe removed a field that was there"
                node["SchemaVersion"] <- Text.Json.Nodes.JsonValue.Create DeployRecord.PreLevelSchemaVersion

                let readBack =
                    Text.Json.JsonSerializer.Deserialize<DeployRecord>(node.ToJsonString(), json)

                let coerced = DeployRecord.coerce readBack

                Expect.equal
                    coerced.VerificationLevel
                    VerificationLevel.Attributed
                    "an absent level coerces to the floor"

                Expect.equal
                    (DeployRecord.canonicalForm readBack)
                    (preLevelCanonicalForm readBack)
                    "and canonicalises to the pre-774 bytes, coerced or not"

                Expect.equal
                    (DeployRecord.canonicalForm coerced)
                    (DeployRecord.canonicalForm readBack)
                    "coercion never moves the bytes a seal covers"
            }

            test "under the verified profile a floor the level does not reach refuses the start, naming both" {
                let sealedRecord, sealedBinding = sealPair baseRecord composition

                let withFloor floor = {
                    optionsFor
                        CompositionProfile.Verified
                        BootVerificationPolicy.LogAndServe
                        (Some sealedRecord)
                        (Some sealedBinding)
                        (NoOpAuditLog()) with
                        MinimumLevel = Some floor
                }

                // The twin: a floor the level meets serves.
                match runWith (withFloor VerificationLevel.Attributed) with
                | Ok result -> Expect.equal result.Verdict BootVerificationVerdict.Verified "a met floor is no finding"
                | Error result -> failtestf "a met floor must serve, got %A" result.Verdict

                match runWith (withFloor VerificationLevel.IsolatedSigner) with
                | Error result ->
                    Expect.isTrue result.RefusedStart "the verified profile refuses"

                    match result.Verdict with
                    | BootVerificationVerdict.BelowVerificationFloor(reading, floor) ->
                        Expect.equal floor VerificationLevel.IsolatedSigner "the floor rides the verdict"
                        Expect.equal reading.Level VerificationLevel.Attributed "and so does the level"
                    | other -> failtestf "expected BelowVerificationFloor, got %A" other

                    let rendered =
                        BootVerificationVerdict.findings result.Verdict |> String.concat " | "

                    Expect.stringContains rendered "isolated-signer" "the finding names the floor"

                    Expect.stringContains
                        rendered
                        "attributed (declared by the record)"
                        "and the level, with its provenance"
                | Ok result ->
                    failtestf "a floor above the level must refuse under the verified profile, got %A" result.Verdict
            }

            test "under the standard log-and-serve profile a missed floor is reported and serves" {
                let sealedRecord, sealedBinding = sealPair baseRecord composition

                let options = {
                    optionsFor
                        CompositionProfile.Standard
                        BootVerificationPolicy.LogAndServe
                        (Some sealedRecord)
                        (Some sealedBinding)
                        (NoOpAuditLog()) with
                        MinimumLevel = Some VerificationLevel.RuntimeQuoted
                }

                match runWith options with
                | Ok result ->
                    Expect.equal
                        (BootVerificationVerdict.label result.Verdict)
                        "below-verification-floor"
                        "the finding is recorded"

                    Expect.isFalse (BootVerificationVerdict.isAffirmative result.Verdict) "and is not affirmative"
                | Error result -> failtestf "log-and-serve must serve, got %A" result.Verdict
            }

            test "a drifted boot stays Drifted under a floor, with its level reported beside it" {
                let sealedRecord, sealedBinding = sealPair baseRecord composition

                let options = {
                    optionsFor
                        CompositionProfile.Standard
                        BootVerificationPolicy.LogAndServe
                        (Some sealedRecord)
                        (Some sealedBinding)
                        (NoOpAuditLog()) with
                        MinimumLevel = Some VerificationLevel.RuntimeQuoted
                }

                match
                    BootVerificationPreflight.run options { composition with Tools = [] }
                    |> Async.RunSynchronously
                with
                | Ok result ->
                    Expect.equal
                        (BootVerificationVerdict.label result.Verdict)
                        "drifted"
                        "drift is the actionable finding"

                    Expect.isSome result.Level "the level is still read for a record whose seal held"
                | Error result -> failtestf "log-and-serve must serve, got %A" result.Verdict
            }

            test "the Unattested provider never claims more than the record is credited with" {
                let observation =
                    RuntimeAttestor.unattested.Observe "any-digest" |> Async.RunSynchronously

                match observation with
                | RuntimeObservation.Unattested _ -> ()
                | other -> failtestf "the in-tree provider must observe nothing, got %A" other

                for declared in
                    [
                        VerificationLevel.Attributed
                        VerificationLevel.IsolatedSigner
                        VerificationLevel.RuntimeQuoted
                    ] do
                    let reading =
                        VerificationLevelReading.read
                            declared
                            VerificationLevelProvenance.DeclaredByRecord
                            (RuntimeAttestor.unattested.Name())
                            observation

                    Expect.equal
                        reading.Level
                        (VerificationLevel.recordCredit declared)
                        "the level is the record's credit, never raised"

                    Expect.equal
                        reading.Provenance
                        VerificationLevelProvenance.DeclaredByRecord
                        "and it is attributed to the record, not to the attestor"

                    Expect.notEqual
                        reading.Level
                        VerificationLevel.RuntimeQuoted
                        "no record, on its own say-so, reaches a runtime quote"
            }

            test "an attestor that observes a runtime quote raises the level, naming its evidence" {
                let sealedRecord, sealedBinding = sealPair baseRecord composition

                let options observation = {
                    optionsFor
                        CompositionProfile.Verified
                        BootVerificationPolicy.RefuseOnDrift
                        (Some sealedRecord)
                        (Some sealedBinding)
                        (NoOpAuditLog()) with
                        MinimumLevel = Some VerificationLevel.RuntimeQuoted
                        Attestor = attestorObserving observation
                }

                match
                    runWith (options (RuntimeObservation.Observed(VerificationLevel.RuntimeQuoted, "sha256:quote")))
                with
                | Ok result ->
                    Expect.equal result.Verdict BootVerificationVerdict.Verified "an observed quote meets the floor"

                    match result.Level with
                    | Some reading ->
                        Expect.equal reading.Level VerificationLevel.RuntimeQuoted "credited with what was observed"

                        Expect.equal
                            reading.Provenance
                            (VerificationLevelProvenance.ObservedByAttestor("fixed", "sha256:quote"))
                            "and the provenance names the attestor and its evidence"
                    | None -> failtest "an affirmative boot reports its level"
                | Error result -> failtestf "an observed quote must serve, got %A" result.Verdict

                // The twin: the same attestor reporting nothing refuses.
                match runWith (options (RuntimeObservation.Unattested "no quote")) with
                | Error result ->
                    Expect.equal
                        (BootVerificationVerdict.label result.Verdict)
                        "below-verification-floor"
                        "without the observation the floor is not met"
                | Ok result ->
                    failtestf "an unobserved quote must not meet a runtime-quoted floor, got %A" result.Verdict
            }
        ]

        testList "unsealed start" [
            test "set in a local loopback run: the check passes and the start is unsealed, recorded as unsealed" {
                Expect.equal
                    (unsealedStartCheck true [] localRun)
                    ConfigValidation.ValidationResult.Ok
                    "a developer's machine may acknowledge it"

                let may = mayStart true [] localRun
                Expect.equal may (Ok()) "a local loopback run with the setting may start unsealed"

                let auditLog = TestAuditLog()

                let options =
                    optionsFor
                        CompositionProfile.Verified
                        BootVerificationPolicy.RefuseOnDrift
                        None
                        None
                        (auditLog :> IAuditLog)

                match declaredStart may options with
                | Ok result ->
                    Expect.equal
                        (BootVerificationVerdict.label result.Verdict)
                        "unsealed"
                        "an allowed unsealed start never reads as verified"
                | Error result -> failtestf "an allowed unsealed start must serve, got %A" result.Verdict

                match auditRows auditLog with
                | [ _, CompositionVerificationRecorded payload ] ->
                    Expect.equal payload.Verdict "unsealed" "the audit row says unsealed too"
                    Expect.isFalse payload.RefusedStart "and that the start was served"
                | other -> failtestf "expected exactly one verification row, got %A" other
            }

            test "set in a container: refused at start" {
                let env = [ "DOTNET_RUNNING_IN_CONTAINER", "true" ]
                unsealedStartCheck true env localRun |> refusedNaming "container"
                Expect.isError (mayStart true env localRun) "a container may not start unsealed"
            }

            test "set in a Kubernetes pod: refused at start" {
                let env = [ "KUBERNETES_SERVICE_HOST", "10.0.0.1" ]
                unsealedStartCheck true env localRun |> refusedNaming "Kubernetes"
            }

            test "set with a listener off loopback: refused at start" {
                let config = {
                    localRun with
                        BindAddress = Some "0.0.0.0"
                }

                unsealedStartCheck true [] config |> refusedNaming "off loopback"
                Expect.isError (mayStart true [] config) "a listener off loopback may not start unsealed"
            }

            test "set with a public base URL: refused at start" {
                let config = {
                    localRun with
                        PublicBaseUrl = Some "https://reports.example.com"
                }

                unsealedStartCheck true [] config |> refusedNaming "PublicBaseUrl"
                Expect.isError (mayStart true [] config) "a public surface may not start unsealed"
            }

            test "set with two replicas: refused at start" {
                let config = {
                    localRun with
                        MultiInstance = {
                            localRun.MultiInstance with
                                ReplicaCount = 2
                        }
                }

                unsealedStartCheck true [] config |> refusedNaming "ReplicaCount = 2"
                Expect.isError (mayStart true [] config) "replicas behind a load balancer may not start unsealed"
            }

            test "set with the urls host setting binding every interface: refused at start" {
                let plan: Config.ServerBinding.ListenPlan option =
                    Some {
                        Source = Config.ServerBinding.HostUrls
                        Urls = [ "http://localhost:5000"; "http://0.0.0.0:80" ]
                    }

                unsealedStartCheckOn plan true [] localRun |> refusedNaming "http://0.0.0.0:80"
                unsealedStartCheckOn plan true [] localRun |> refusedNaming "ASPNETCORE_URLS"
            }

            test "set with a Kestrel endpoint off loopback: refused at start" {
                let plan: Config.ServerBinding.ListenPlan option =
                    Some {
                        Source = Config.ServerBinding.KestrelEndpoints
                        Urls = [ "http://*:5000" ]
                    }

                unsealedStartCheckOn plan true [] localRun |> refusedNaming "Kestrel:Endpoints"
            }

            test "set with a listener naming no address: refused at start" {
                let plan: Config.ServerBinding.ListenPlan option =
                    Some {
                        Source = Config.ServerBinding.KestrelEndpoints
                        Urls = []
                    }

                unsealedStartCheckOn plan true [] localRun |> refusedNaming "names no address"
            }

            test "set with the urls host setting on loopback, or with no listener: the check passes" {
                let plan: Config.ServerBinding.ListenPlan option =
                    Some {
                        Source = Config.ServerBinding.HostUrls
                        Urls = [ "http://localhost:5000"; "https://127.0.0.1:5001"; "http://[::1]:5002" ]
                    }

                Expect.equal
                    (unsealedStartCheckOn plan true [] localRun)
                    ConfigValidation.ValidationResult.Ok
                    "every address on loopback is a developer's machine"

                Expect.equal
                    (unsealedStartCheckOn None true [] localRun)
                    ConfigValidation.ValidationResult.Ok
                    "a worker has no listener, and no deployed signal"

                unsealedStartCheckOn None true [ "DOTNET_RUNNING_IN_CONTAINER", "true" ] localRun
                |> refusedNaming "container"
            }

            test "set, local, and given a bad record: the whole declared check refuses it" {
                let sealedRecord, sealedBinding = sealPair baseRecord composition

                let tampered = {
                    sealedRecord with
                        Record = {
                            sealedRecord.Record with
                                TenantId = "tenant-elsewhere"
                        }
                }

                let may = mayStart true [] localRun
                Expect.equal may (Ok()) "the setting is admissible here, so nothing else refuses this start"

                let options =
                    optionsFor
                        CompositionProfile.Standard
                        BootVerificationPolicy.RefuseOnDrift
                        (Some tampered)
                        (Some sealedBinding)
                        (NoOpAuditLog())

                match declaredStart may options with
                | Error result ->
                    Expect.equal
                        (BootVerificationVerdict.label result.Verdict)
                        "unverified"
                        "the setting never relaxes a record that is supplied"
                | Ok result -> failtestf "a supplied record that does not verify must refuse, got %A" result.Verdict
            }

            test "unset, local, and given no record: refused unsealed, naming the setting" {
                Expect.equal
                    (unsealedStartCheck false [] localRun)
                    ConfigValidation.ValidationResult.Ok
                    "the start-up check has nothing to say about an unset setting"

                let may = mayStart false [] localRun

                match may with
                | Error reason ->
                    Expect.stringContains
                        reason
                        ConfigKeys.Names.acceptUnsealedStart
                        "a developer refused on their own machine is told which setting lets them start"
                | Ok() -> failtest "unset, a run with no record may not start unsealed, on a developer's machine too"

                let options =
                    optionsFor CompositionProfile.Standard BootVerificationPolicy.LogAndServe None None (NoOpAuditLog())

                match declaredStart may options with
                | Error result -> Expect.equal (BootVerificationVerdict.label result.Verdict) "unsealed" ""
                | Ok _ -> failtest "a declared signed start with no record and no acknowledgement must refuse"
            }

            test "unset anywhere: the start-up check passes, so a host with no signed start is unaffected" {
                Expect.equal
                    (unsealedStartCheck false [ "DOTNET_RUNNING_IN_CONTAINER", "true" ] localRun)
                    ConfigValidation.ValidationResult.Ok
                    "only the acknowledgement is judged"
            }

            test "the setting reads on in the spellings every registry boolean accepts, and off otherwise" {
                for raw in [ "true"; "TRUE"; " 1 "; "yes"; "On" ] do
                    Expect.isTrue (Config.ServerBinding.unsealedStartAccepted (Some raw)) (sprintf "%s reads on" raw)

                for raw in [ "false"; "0"; "maybe"; "" ] do
                    Expect.isFalse (Config.ServerBinding.unsealedStartAccepted (Some raw)) (sprintf "%s reads off" raw)

                Expect.isFalse (Config.ServerBinding.unsealedStartAccepted None) "unset reads off"
            }
        ]

        testList "HTTP pipeline" [
            test
                "a schema-5 recording is silent on the pipeline: no drift, the stages are unrecorded, and no block is framed" {
                let observed = planned basePlan

                let legacy = {
                    observed with
                        SchemaVersion = CompositionManifest.ConfigKeySchemaVersion
                        Pipeline = Unchecked.defaultof<string list>
                }

                Expect.isNonEmpty (CompositionManifest.pipeline observed) "the running composition mounts stages"
                Expect.isFalse (CompositionManifest.recordsPipeline legacy) "a schema-5 manifest never carried them"
                Expect.isEmpty (BootVerificationPreflight.compare legacy observed) "silence is not drift"

                match BootVerificationPreflight.unrecorded legacy observed with
                | [ PipelineUnrecorded stages ] ->
                    Expect.equal stages (CompositionManifest.pipeline observed) "the mounted stages, in order"
                | other -> failtestf "expected the pipeline to be unrecorded, got %A" other

                Expect.isFalse
                    ((BootVerificationPreflight.compositionCanonicalForm legacy).Contains
                        BootVerificationPreflight.PipelineFramingVersion)
                    "no pipeline block is framed for a manifest too old to carry one"

                Expect.stringContains
                    (BootVerificationPreflight.compositionCanonicalForm observed)
                    BootVerificationPreflight.PipelineFramingVersion
                    "a current manifest frames it"
            }

            test "a stage mounted or moved between two recorded boots is drift naming both orders" {
                let observed = planned basePlan
                let stages = CompositionManifest.pipeline observed
                let recorded = observed |> CompositionManifest.withPipeline (List.rev stages)

                match BootVerificationPreflight.compare recorded observed with
                | [ PipelineChanged(was, now) ] ->
                    Expect.equal was (List.rev stages) "the sealed order"
                    Expect.equal now stages "the running order"
                | other -> failtestf "expected one PipelineChanged finding, got %A" other
            }
        ]
    ]