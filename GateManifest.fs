// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

/// The forge gate's model of itself: ONE list of what the gate runs, in
/// which lanes, where (locally under `VerifyAll`, in a CI job, at release),
/// reading what, within what budget and above what floor.
///
/// Everything that used to restate the list is a render of these rows:
/// `BuildConfig.TestPacks` (`packs`), the pure lane (the `Reads = []` pack
/// rows), CI's `EXPECTED_PACKS` floor (`ciFloor`), the CI table in
/// `CLAUDE.md` (`ciTable`), the scrubbed-environment allowlist each pack is
/// launched under (`Gate.scrubbedFor`), `VerifyGate`'s gated targets and
/// stale-holder bound (`gatedTargets`, `fullBudget`), and the trailer
/// `VerifyAll` prints naming the rows it did not run. **A new gate is a row
/// here; nothing else is edited by hand.** `dotnet run -- Gate --check`
/// refuses a render that drifted and `Gate --render` rewrites it.
///
/// FAKE-free and source-linked into `ToolUp.Platform.Build.Tests`, so the
/// driver and `GateManifestTests` read one list rather than one of them
/// scraping `Build.fs`. The rows' `Body` legs need the driver's own
/// functions, so `rows` takes them as a record; the tests pass `unbound`,
/// whose every body answers `Pending`, and read the data.
module ToolUp.Forge.GateManifest

open System
open System.Text.RegularExpressions
open ToolUp.Platform
open ToolUp.Platform.Build
open ToolUp.Forge.TestLane

/// The leg bodies the driver binds. Each returns the leg's own `Verdict`;
/// a floor on the row is applied by the fold, never by the body.
type Bodies = {
    GateReconcile: unit -> Verdict
    ClientTier: unit -> Verdict
    Samples: unit -> Verdict
    Analyzers: unit -> Verdict
    ScopeLiterals: unit -> Verdict
    ServiceConfigFold: unit -> Verdict
    DeprecatedNavGroupFallback: unit -> Verdict
    FuaranOneVersionPerFamily: unit -> Verdict
    FuaranPublishedConsumerBuild: unit -> Verdict
    FuaranRuntimeBinding: unit -> Verdict
    MergeDrivers: unit -> Verdict
    AIWireFable: unit -> Verdict
    AIWireConformanceFable: unit -> Verdict
    DocSnippets: unit -> Verdict
    SourceCitations: unit -> Verdict
    BlobResultsChecked: unit -> Verdict
    RawControlBytes: unit -> Verdict
    Templates: unit -> Verdict
    PackagedModuleTemplate: unit -> Verdict
    DataPlatformTemplate: unit -> Verdict
    BrowserSmoke: unit -> Verdict
    SemVerBump: unit -> Verdict
    ReleaseChannel: unit -> Verdict
    PublishedPackages: unit -> Verdict
}

/// Every body answers `Pending`: the shape a reader of the DATA passes.
let unbound: Bodies =
    let unboundBody () =
        Verdict.Pending "body not bound — the manifest was read without the driver"

    {
        GateReconcile = unboundBody
        ClientTier = unboundBody
        Samples = unboundBody
        Analyzers = unboundBody
        ScopeLiterals = unboundBody
        ServiceConfigFold = unboundBody
        DeprecatedNavGroupFallback = unboundBody
        FuaranOneVersionPerFamily = unboundBody
        FuaranPublishedConsumerBuild = unboundBody
        FuaranRuntimeBinding = unboundBody
        MergeDrivers = unboundBody
        AIWireFable = unboundBody
        AIWireConformanceFable = unboundBody
        DocSnippets = unboundBody
        SourceCitations = unboundBody
        BlobResultsChecked = unboundBody
        RawControlBytes = unboundBody
        Templates = unboundBody
        PackagedModuleTemplate = unboundBody
        DataPlatformTemplate = unboundBody
        BrowserSmoke = unboundBody
        SemVerBump = unboundBody
        ReleaseChannel = unboundBody
        PublishedPackages = unboundBody
    }

/// The required-check aggregator job in `checks.yml` that depends on every
/// parallel `VerifyAll` subset job.
[<Literal>]
let VerifyAllJob = "verify-all"

/// The fast pre-check job in `checks.yml` that skips re-running on `push` to
/// `main` when a green branch run already covered the exact git tree.
[<Literal>]
let GateCheckJob = "gate-check"

/// The four parallel `VerifyAll` subset jobs in `checks.yml`. Together their
/// rows partition the `Local` full lane; each job's `EXPECTED_PACKS` floor is
/// `Gate.ciFloor <job> manifest`.
[<Literal>]
let VerifyPlatformJob = "verify-platform"

[<Literal>]
let VerifyPacksJob = "verify-packs"

[<Literal>]
let VerifySamplesJob = "verify-samples"

[<Literal>]
let VerifyCobuildJob = "verify-cobuild"

/// Each parallel `VerifyAll` CI job paired with the `--subset` name it passes
/// to `VerifyAll`. Every `Local` full-lane row belongs to exactly one job.
let verifyAllSubsetJobs: (string * string) list = [
    VerifyPlatformJob, "platform"
    VerifyPacksJob, "packs"
    VerifySamplesJob, "samples"
    VerifyCobuildJob, "cobuild"
]

/// The job that sets the PostgreSQL connection variables against a service and
/// runs, whole, every pack whose row reads one of them.
[<Literal>]
let PostgresLiveJob = "postgres-live"

/// Every lane that runs the test packs. `preflight` is not one of them: it
/// runs no behavioural pack, and a row joins it only by `preflight` below.
let private everyLane = set [ Lane.Pure; Lane.Fast; Lane.Affected; Lane.Full ]

/// Every lane but `pure`: a leg that reads the tree, a toolchain or the
/// network is the opposite of that lane's claim.
let private readingLanes = set [ Lane.Fast; Lane.Affected; Lane.Full ]

let private local = set [ Site.Local; Site.Ci VerifyPacksJob ]

let private minutes (m: float) = Some(TimeSpan.FromMinutes m)
let private seconds (s: float) = Some(TimeSpan.FromSeconds s)

/// An Expecto pack `VerifyAll` runs. Its lanes follow its inputs: a pack
/// whose own test sources read nothing (`Reads = []`, the grep
/// `PureLaneTests` re-runs) is in the `pure` lane; every pack is in the
/// other three.
let private pack name project (reads: Input list) : GateLeg<Lane> = {
    Name = name
    Kind = LegKind.ExpectoPack project
    Lanes = if List.isEmpty reads then everyLane else readingLanes
    Where = local
    Reads = reads
    Budget = None
    Floor = None
}

/// A leg of `VerifyAll` with a body of its own.
let private leg name (body: unit -> Verdict) (lanes: Set<Lane>) (reads: Input list) : GateLeg<Lane> = {
    Name = name
    Kind = LegKind.Body body
    Lanes = lanes
    Where = local
    Reads = reads
    Budget = None
    Floor = None
}

/// A row CI (or the release workflow) runs and `VerifyAll` does not. Its
/// lanes are `Full` alone — it belongs to the gate's model, not to a lane's
/// selection — and the trailer `VerifyAll` prints names it with its reads.
let private elsewhere name kind (where: Site list) (reads: Input list) : GateLeg<Lane> = {
    Name = name
    Kind = kind
    Lanes = set [ Lane.Full ]
    Where = set where
    Reads = reads
    Budget = None
    Floor = None
}

let private seed (b: TimeSpan option) (row: GateLeg<Lane>) = { row with Budget = b }
let private floor' (f: Floor) (row: GateLeg<Lane>) = { row with Floor = Some f }

/// The row also runs in the `preflight` lane: the gate's cheap,
/// deterministic checks (`docs/platform/testing-conventions.md`, "The
/// `preflight` lane"). A row joins it only when it is minutes or less on its
/// own, reads nothing beyond the tree, git and the Node toolchain, and is a
/// check rather than a behavioural suite.
let private preflight (row: GateLeg<Lane>) = {
    row with
        Lanes = Set.add Lane.Preflight row.Lanes
}

/// The row also runs in the `prose` lane (`docs/platform/testing-conventions.md`,
/// "The `prose` lane"): it opens forge's prose. A Platform-family pack runs
/// there only its lists in `TestLane.Lists.proseNames`; any other row runs
/// whole. `proseFindings` holds the lane to the paths it covers.
let private prose (row: GateLeg<Lane>) = {
    row with
        Lanes = Set.add Lane.Prose row.Lanes
}

let private also (site: Site) (row: GateLeg<Lane>) = {
    row with
        Where = Set.add site row.Where
}

/// Move a `Local` row from the default `verify-packs` CI subset job onto one
/// of the other parallel `VerifyAll` subset jobs, keeping `Site.Local` and any
/// additional CI sites intact.
let private onVerifyJob (job: string) (row: GateLeg<Lane>) = {
    row with
        Where = row.Where |> Set.remove (Site.Ci VerifyPacksJob) |> Set.add (Site.Ci job)
}

let private env (names: string list) = names |> List.map Input.Env

let private apiKeys =
    env [ "ANTHROPIC_API_KEY"; "OPENAI_API_KEY"; "GEMINI_API_KEY" ]

/// The variables the residue pack's own sources read, each gating an arm or
/// a regeneration; each part's pack declares its own beside its row. `PATH`
/// is ambient toolchain, not an input, and is not here. Harness-wide
/// variables (`TOOLUP_TEST_LANE`, `TOOLUP_TEST_LISTS`, `TOOLUP_TEST_ARGS`)
/// belong to the driver, not to a row.
///
/// Here and in the rows below, a retired approval switch (`Approve.retired`)
/// is an input of each pack that reads its stem, though it admits nothing: a
/// set one fails that stem's tests, so it still decides the verdict.
let private platformEnv =
    env [
        "TOOLUP_FEDERATION_SPEC_DIR"
        "TOOLUP_FACT_SPEC_DIR"
        "TOOLUP_APPROVE"
        "TOOLUP_APPROVE_COMPOSITION"
        "TOOLUP_AUTH_MODE"
        "TOOLUP_BUNDLE_FIXTURE_DIR"
        "TOOLUP_EMIT_WIRE_FIXTURES"
        "TOOLUP_NEUTRALITY_REQUIRED"
        "TOOLUP_NEUTRALITY_TOKENS"
        "TOOLUP_REGEN_AUDIT_EVENT_REFERENCE"
        "TOOLUP_REGEN_CONFIG_REFERENCE"
        "TOOLUP_REGEN_TRUST_BOUNDARIES"
        "TOOLUP_REPLICA_COUNT"
        "TOOLUP_SECRETS_MASTER_KEY"
        "TOOLUP_SECRET_STORE"
        "TOOLUP_TRANSITION_PIN_OUT"
    ]

let private cloudParityEnv =
    env [
        "TOOLUP_PARITY_AZURITE"
        "TOOLUP_PARITY_FAKEGCS"
        "TOOLUP_PARITY_FAKEGCS_BUCKET"
        "TOOLUP_PARITY_LOCALSTACK"
        "TOOLUP_PARITY_LOCALSTACK_BUCKET"
        "TOOLUP_PARITY_LOCALSTACK_REGION"
        "TOOLUP_PARITY_LOCALSTACK_SECRETS"
        "TOOLUP_PARITY_LOCALSTACK_SECRETS_ENDPOINT"
    ]

/// One variable set per connector backend; each remote arm reports Pending
/// without its set, so the pack is green on a credential-free checkout.
let private dataSourcesEnv =
    let backend prefix (suffixes: string list) =
        suffixes |> List.map (fun s -> "TOOLUP_" + prefix + "_" + s)

    env (
        backend "ATHENA" [
            "CREDENTIAL_JSON"
            "DATABASE"
            "ISOLATED_DATABASE"
            "OUTPUT_LOCATION"
            "REGION"
            "SAMPLE_SQL"
            "TABLE"
            "WORKGROUP"
        ]
        @ backend "BIGQUERY" [
            "CREDENTIAL_JSON"
            "DATASET_ID"
            "ISOLATED_DATASET"
            "LOCATION"
            "MAX_BYTES"
            "PROJECT_ID"
            "SAMPLE_SQL"
            "TABLE"
        ]
        @ backend "GA4" [ "CLIENT_ID"; "CLIENT_SECRET"; "PROPERTY_ID"; "REFRESH_TOKEN" ]
        @ backend "REDSHIFT" [
            "CLUSTER_IDENTIFIER"
            "CREDENTIAL_JSON"
            "DATABASE"
            "DB_USER"
            "ISOLATED_SCHEMA"
            "REGION"
            "SAMPLE_SQL"
            "SCHEMA"
            "SECRET_ARN"
            "TABLE"
            "WORKGROUP_NAME"
        ]
        @ backend "SNOWFLAKE" [
            "ACCOUNT"
            "AUTHENTICATOR"
            "CREDENTIAL"
            "DATABASE"
            "ISOLATED_SCHEMA"
            "PRIVATE_KEY_FILE"
            "ROLE"
            "SAMPLE_SQL"
            "SCHEMA"
            "TABLE"
            "USER"
            "WAREHOUSE"
        ]
        @ backend "SQL" [ "BACKEND"; "CONNECTION_STRING"; "PASSWORD"; "SAMPLE_SQL"; "SCHEMA"; "TABLE" ]
        @ backend "SYNAPSE" [
            "AUTH"
            "CREDENTIAL"
            "DATABASE"
            "ISOLATED_SCHEMA"
            "SAMPLE_SQL"
            "SCHEMA"
            "SERVER"
            "TABLE"
            "USER"
        ]
    )

/// How a pack row is run as several processes side by side: its name, how many,
/// and the declared variables its shards may hold at once.
type ShardedRow = {
    Row: string
    Count: int
    Shared: string list
}

/// The pack rows `VerifyAll` runs as shards in the lanes `shardedLanes` names.
/// A row belongs here when it alone decides how long the packs take: every
/// shard starts the pack over again, so sharding a short pack costs time. Its
/// pack divides its own lists (`PackEntry.runSharded`), and `checks.yml` runs
/// one shard per matrix leg of the row's job.
let shardedRows: ShardedRow list = [
    {
        Row = "Platform"
        Count = 3
        // The neutrality guard's switch and token list, set by every local
        // run and only read. Every other variable the row declares keeps its
        // shards apart while it is set: it names a store, or a file to write.
        Shared = [ "TOOLUP_NEUTRALITY_REQUIRED"; "TOOLUP_NEUTRALITY_TOKENS" ]
    }
]

/// The lanes that run a sharded row's lists in full, or near it. A lane that
/// selects a few lists by name runs them in one process.
let shardedLanes = set [ Lane.Full; Lane.Fast ]

/// How `VerifyAll` runs `declared` in `lane`: the pack's own division
/// (`TestLane.Shards`) behind the driver's seam.
let internal shardingIn (lane: Lane) (declared: ShardedRow) : Gate.Sharding = {
    Count = if Set.contains lane shardedLanes then declared.Count else 1
    Environment =
        fun index account -> [
            Shards.VariableName,
            Shards.render {
                Index = index
                Count = declared.Count
            }
            Shards.AccountVariableName, account
        ]
    Reconcile =
        fun texts ->
            let accounts = texts |> List.map Shards.parseAccount

            match
                accounts
                |> List.choose (function
                    | Error why -> Some why
                    | Ok _ -> None)
            with
            | [] -> accounts |> List.choose Result.toOption |> Shards.accountFindings declared.Count
            | unread -> unread
    Shared = declared.Shared |> List.map (fun name -> "env:" + name) |> Set.ofList
}

/// The trees a pack row's cases read as they lie on disk, what git ignores
/// included: a file a leg rewrites or deletes under the read fails it, so no
/// leg that writes in one runs beside the row (`Gate.registerWalks`).
let treeWalkers: (string * string list) list = [
    "Platform", [ "src"; "samples" ]
    "Platform.Remoting", [ "src"; "samples" ]
    "Platform.Scope", [ "src" ]
    "Platform.PublicApi", [ "src" ]
    "Platform.Build", [ "src"; "samples"; "tests"; "tools"; "templates"; "docs-snippets" ]
    // It packs a project of `src/` from the build output there.
    "AICookbooks", [ "src" ]
]

/// The build output of each project the solution builds under `src/`, one
/// project at a time: `src/**/obj` would overlap every tree under `src/`.
let private builtProjects: string list =
    IO.File.ReadAllText(IO.Path.Combine(__SOURCE_DIRECTORY__, "ToolUp.Forge.sln"))
    |> Gate.solutionProjects
    |> List.filter _.StartsWith("src/")
    |> List.collect (fun project ->
        let dir = project.Substring(0, project.LastIndexOf '/')
        [ dir + "/bin"; dir + "/obj" ])

/// What every body row of `rows` writes outside its own temp directory, and
/// so when `VerifyAll` runs it. `GateReconcile` and `Gate --check` are red for
/// a body row that is not here. The shared package folder and npm's cache are
/// named nowhere: both are written by any number of processes at once.
let internal bodyRows: Gate.BodyRow list =
    let row turn name writes : Gate.BodyRow = {
        Row = name
        Turn = turn
        Writes = writes
    }

    let beside = row Gate.BodyTurn.Beside
    let alone = row Gate.BodyTurn.Alone
    let last = row Gate.BodyTurn.Last

    let publishedConsumerBuildWrites = [
        "obj/fuaran-publishedconsumerbuild-build"
        "obj/fuaran-publishedconsumerbuild-feed"
        "obj/fuaran-publishedconsumerbuild-packages"
    ]

    [
        // Its temp check reads what every other row left in the run's temp root.
        last "GateReconcile" []
        beside "ClientTier" [
            "src/ToolUp.AI.Client.Tests/node_modules"
            "src/ToolUp.AI.Client.Tests/output"
            "obj/gate-client-tier"
        ]
        // Each sample is built on the solution build's output, some of which the
        // build writes again.
        beside "Samples" ("samples" :: "obj/gate-samples" :: builtProjects)
        beside "FuaranPublishedConsumerBuild" publishedConsumerBuildWrites

        // Seconds each: a process of its own would cost what it saves.
        alone "Analyzers" []
        alone "ScopeLiterals" []
        alone "ServiceConfigFold" []
        alone "DeprecatedNavGroupFallback" []
        alone "FuaranOneVersionPerFamily" []
        alone "FuaranRuntimeBinding" [ "obj/fuaran-references-packages" ]
        alone "MergeDrivers" []
        alone "SourceCitations" []
        alone "BlobResultsChecked" []
        alone "RawControlBytes" []

        // Rows `VerifyAll` does not run.
        alone "AI.Wire.Fable" [ "src/ToolUp.AI.Wire.Fable.Tests/output"; "src/**/obj" ]
        alone "AI.Wire.Conformance.Fable" [ "src/ToolUp.AI.Wire.Conformance/Fable/output"; "src/**/obj" ]
        alone "DocSnippets" [ "docs-snippets"; "src/**/obj"; "src/**/bin" ]
        alone "Templates" [ "src/**/obj"; "src/**/bin" ]
        alone "PackagedModuleTemplate" [ "src/**/obj"; "src/**/bin" ]
        alone "DataPlatformTemplate" [ "src/**/obj"; "src/**/bin" ]
        alone "BrowserSmoke" [ "tests/BrowserSmoke"; "samples/HelloWorld"; "src/**/obj"; "src/**/bin" ]
        alone "SemVerBump" []
        alone "ReleaseChannel" publishedConsumerBuildWrites
        alone "PublishedPackages" []
    ]

/// The time limit on every case of every pack the gate runs, on a workstation
/// and in CI: this value and no other (`Build.fs` hands it to the pack host).
///
/// Measured over every pack on a workstation at full load (2026-12-23), the
/// slowest honest case took 290 seconds: a browser render that takes 5 on an
/// idle machine. The next took 98. Fifteen minutes is three times the slowest,
/// and a job that runs a pack still has room to report the hang before its own
/// `timeout-minutes` ends it. Do not raise it for one slow case: that case
/// declares its own, as `[limit 25 min]` in its name.
let caseLimit = TimeSpan.FromMinutes 15.

/// Where a hung pack's threads are recorded. Under `obj/`, which git ignores and
/// which outlives the run's temp root; a CI job that runs a pack keeps it as an artefact.
[<Literal>]
let HangRecordsDir = "obj/gate-hangs"

/// The rows. Order is the order `VerifyAll` reports them: the packs, then the
/// legs, then the rows that run elsewhere. It is the order they run in too when
/// one runs at a time; `bodyRows` says when a leg runs otherwise.
/// A row's `Budget` here is its
/// SEED (`seed`): the figure it keeps when the committed timings record
/// (`gate-timings.json`) carries no measured median for it.
/// `withRecordedBudgets` replaces every seed the record measures, and
/// `budgetSource` says which one a row's budget is. A row with neither a
/// measurement nor a seed carries no budget rather than a guess.
let rows (b: Bodies) : GateLeg<Lane> list = [
    pack
        "Platform"
        "src/ToolUp.Platform.Tests/ToolUp.Platform.Tests.fsproj"
        ([ Input.Tree; Input.Git; Input.Docker ] @ platformEnv)
    |> seed (minutes 15.)
    |> prose
    |> onVerifyJob VerifyPlatformJob
    // The Platform pack partitioned by server part: each part's pack holds the
    // lists whose test files reach that part and no later one, and references
    // only the part's closure (docs/migrations/1194-platform-pack-partition.md).
    pack
        "Platform.Remoting"
        "src/ToolUp.Platform.Tests.Remoting/ToolUp.Platform.Tests.Remoting.fsproj"
        ([ Input.Tree; Input.Git; Input.Docker ]
         @ env [
             "TOOLUP_MODEL_EXECUTION_CORPUS"
             "TOOLUP_NEUTRALITY_REQUIRED"
             "TOOLUP_NEUTRALITY_TOKENS"
             "TOOLUP_APPROVE"
             "TOOLUP_APPROVE_BRANDKIT"
             "TOOLUP_REGEN_LOCALIZATION_SKELETON"
             "TOOLUP_REGEN_PLATFORM_CLIENT_PROXIES"
             "TOOLUP_REGEN_PLATFORM_DECODERS"
             "TOOLUP_REGEN_PLATFORM_JSON_DECODERS"
             "TOOLUP_TEST_AGE_CONNSTRING"
         ])
    |> seed (minutes 2.)
    |> prose
    pack "Platform.Infra" "src/ToolUp.Platform.Tests.Infra/ToolUp.Platform.Tests.Infra.fsproj" [ Input.Tree ]
    |> seed (seconds 20.)
    pack
        "Platform.Config"
        "src/ToolUp.Platform.Tests.Config/ToolUp.Platform.Tests.Config.fsproj"
        ([ Input.Tree ]
         @ env [
             "TOOLUP_AUTH_MODE"
             "TOOLUP_REPLICA_COUNT"
             "TOOLUP_SECRETS_MASTER_KEY"
             "TOOLUP_SECRET_STORE"
         ])
    |> seed (seconds 10.)
    pack
        "Platform.Scope"
        "src/ToolUp.Platform.Tests.Scope/ToolUp.Platform.Tests.Scope.fsproj"
        ([ Input.Tree ] @ env [ "TOOLUP_AUTH_MODE"; "TOOLUP_OIDC_AUDIENCE" ])
    |> seed (seconds 10.)
    pack
        "Platform.Jobs"
        "src/ToolUp.Platform.Tests.Jobs/ToolUp.Platform.Tests.Jobs.fsproj"
        ([ Input.Tree ] @ env [ "TOOLUP_OAUTH_REDIRECT_BASE"; "TOOLUP_REDIS_CONNECTION" ])
    |> seed (seconds 20.)
    pack "Platform.Audit" "src/ToolUp.Platform.Tests.Audit/ToolUp.Platform.Tests.Audit.fsproj" [ Input.Tree ]
    |> seed (seconds 10.)
    pack
        "Platform.PublicApi"
        "src/ToolUp.Platform.Tests.PublicApi/ToolUp.Platform.Tests.PublicApi.fsproj"
        ([ Input.Tree ] @ env [ "TOOLUP_APPROVE"; "TOOLUP_APPROVE_API" ])
    |> seed (minutes 1.5)
    // The public-API baseline check: one list, the approval gate over every
    // packable project's built surface. A check, not a behavioural suite.
    |> preflight
    pack "Forms" "src/ToolUp.Forms.Tests/ToolUp.Forms.Tests.fsproj" [ Input.Tree ]
    pack "Scheduling" "src/ToolUp.Scheduling.Tests/ToolUp.Scheduling.Tests.fsproj" [ Input.Tree ]
    // Each per-provider arm runs when its key is set and reports Pending
    // otherwise, so a fresh checkout is green without credentials.
    pack
        "AIProviders"
        "src/ToolUp.AIProviders.Tests/ToolUp.AIProviders.Tests.fsproj"
        ([ Input.Tree; Input.Network ] @ apiKeys @ env [ "AZURE_OPENAI_ENDPOINT" ])
    pack "Stripe" "src/ToolUp.Stripe.Tests/ToolUp.Stripe.Tests.fsproj" [ Input.Tree ]
    pack
        "Platform.Build"
        "src/ToolUp.Platform.Build.Tests/ToolUp.Platform.Build.Tests.fsproj"
        ([ Input.Tree; Input.Git ] @ env [ "TOOLUP_APPROVE"; "TOOLUP_APPROVE_API" ])
    |> prose
    |> preflight
    pack "Remoting.Analyzers" "src/ToolUp.Remoting.Analyzers.Tests/ToolUp.Remoting.Analyzers.Tests.fsproj" [
        Input.Tree
    ]
    pack
        "Cli"
        "src/ToolUp.Cli.Tests/ToolUp.Cli.Tests.fsproj"
        ([ Input.Tree ]
         @ env [
             "TOOLUP_ADMIN_ENDPOINT"
             "TOOLUP_ADMIN_TOKEN"
             "TOOLUP_HELM_PATH"
             "TOOLUP_TEST_POSTGRES"
         ])
    |> also (Site.Ci PostgresLiveJob)
    pack "Voice" "src/ToolUp.Voice.Tests/ToolUp.Voice.Tests.fsproj" []
    pack "AICookbooks" "src/ToolUp.AICookbooks.Tests/ToolUp.AICookbooks.Tests.fsproj" [ Input.Tree ]
    pack "Algorithms" "src/ToolUp.Algorithms.Tests/ToolUp.Algorithms.Tests.fsproj" [ Input.Tree ]
    pack "AlgorithmProviders" "src/ToolUp.AlgorithmProviders.Tests/ToolUp.AlgorithmProviders.Tests.fsproj" []
    // Every emulator leg is env-gated; the `cloud-parity` job arms the
    // Azurite one and asserts a case floor of its own.
    pack
        "Cloud.Parity"
        "src/ToolUp.Cloud.Parity.Tests/ToolUp.Cloud.Parity.Tests.fsproj"
        ([ Input.Tree; Input.Docker ] @ cloudParityEnv)
    |> also (Site.Ci "cloud-parity")
    pack "ArtefactSigning" "src/ToolUp.ArtefactSigning.Tests/ToolUp.ArtefactSigning.Tests.fsproj" [ Input.Tree ]
    pack "Reporting.Docx" "src/Reporting/Docx.Tests/ToolUp.Reporting.Docx.Tests.fsproj" [ Input.Tree ]
    pack "Reporting.Xlsx" "src/Reporting/Xlsx.Tests/ToolUp.Reporting.Xlsx.Tests.fsproj" [ Input.Tree ]
    pack
        "DataSources"
        "src/ToolUp.DataSources.Tests/ToolUp.DataSources.Tests.fsproj"
        ([ Input.Tree; Input.Network ] @ dataSourcesEnv)
    pack
        "OpenXml"
        "src/ToolUp.OpenXml.Tests/ToolUp.OpenXml.Tests.fsproj"
        ([ Input.Tree ] @ env [ "TOOLUP_APPROVE"; "TOOLUP_APPROVE_OPENXML_GOLDENS" ])
    pack "OpenXml.Spreadsheet" "src/ToolUp.OpenXml.Spreadsheet.Tests/ToolUp.OpenXml.Spreadsheet.Tests.fsproj" [
        Input.Tree
    ]
    pack "AssetStore" "src/ToolUp.AssetStore.Tests/ToolUp.AssetStore.Tests.fsproj" []
    pack "OpenXml.SvgRasterizer.Skia" "src/SvgRasterizers/Skia.Tests/ToolUp.OpenXml.SvgRasterizer.Skia.Tests.fsproj" [
        Input.Tree
    ]
    pack "Reporting" "src/ToolUp.Reporting.Tests/ToolUp.Reporting.Tests.fsproj" []
    pack "Offline" "src/ToolUp.Offline.Tests/ToolUp.Offline.Tests.fsproj" [ Input.Tree ]
    // Every out-of-process case starts a real child through `dotnet exec`.
    pack "Companions.Isolation" "src/ToolUp.Companions.Isolation.Tests/ToolUp.Companions.Isolation.Tests.fsproj" [
        Input.Tree
    ]
    // The offline self-test pack only; the live replay and judge arms
    // report Pending unless a provider key is set.
    pack "AI.Evaluation" "src/ToolUp.AI.Evaluation/ToolUp.AI.Evaluation.fsproj" ([ Input.Tree ] @ apiKeys)
    pack "TriageCalibration" "tools/ToolUp.TriageCalibration.Tests/ToolUp.TriageCalibration.Tests.fsproj" [ Input.Tree ]
    pack "Tabular" "src/ToolUp.Tabular.Tests/ToolUp.Tabular.Tests.fsproj" [ Input.Tree ]
    pack
        "Platform.Classification"
        "src/ToolUp.Platform.Classification.Tests/ToolUp.Platform.Classification.Tests.fsproj"
        [ Input.Tree ]
    pack "Platform.DataSubject" "src/ToolUp.Platform.DataSubject.Tests/ToolUp.Platform.DataSubject.Tests.fsproj" [
        Input.Tree
    ]
    pack
        "Reporting.HtmlPdf"
        "src/Reporting/HtmlPdf.Tests/ToolUp.Reporting.HtmlPdf.Tests.fsproj"
        ([ Input.Tree; Input.Browser ] @ env [ "PLAYWRIGHT_BROWSERS_PATH" ])
    // A companion family's tests beside the family, building
    // against its closure and hosting the contract packs it conforms to.
    pack "Webhooks" "src/Webhooks/ToolUp.Webhooks.Tests/ToolUp.Webhooks.Tests.fsproj" []
    pack "JobSchedulers" "src/JobSchedulers/ToolUp.JobSchedulers.Tests/ToolUp.JobSchedulers.Tests.fsproj" [ Input.Tree ]
    pack
        "NotificationChannels"
        "src/NotificationChannels/ToolUp.NotificationChannels.Tests/ToolUp.NotificationChannels.Tests.fsproj"
        ([ Input.Tree ] @ env [ "TOOLUP_REDIS_CONNECTION" ])
    pack "AuditSinks" "src/AuditSinks/ToolUp.AuditSinks.Tests/ToolUp.AuditSinks.Tests.fsproj" [ Input.Tree ]
    pack
        "Storage"
        "src/Storage/ToolUp.Storage.Tests/ToolUp.Storage.Tests.fsproj"
        ([ Input.Tree; Input.Network ]
         @ env [
             "TOOLUP_AWS_S3_BUCKET"
             "TOOLUP_AZURE_STORAGE_CONNECTION_STRING"
             "TOOLUP_GCS_BUCKET"
             "GOOGLE_APPLICATION_CREDENTIALS"
         ])
    pack
        "Secrets"
        "src/Secrets/ToolUp.Secrets.Tests/ToolUp.Secrets.Tests.fsproj"
        ([ Input.Tree; Input.Network ]
         @ env [
             "TOOLUP_AWS_SECRETS_REGION"
             "TOOLUP_AZURE_KEY_VAULT_URL"
             "TOOLUP_GCP_PROJECT_ID"
             "GOOGLE_APPLICATION_CREDENTIALS"
             "VAULT_ADDR"
             "VAULT_NAMESPACE"
             "VAULT_TOKEN"
         ])
    pack
        "EmbeddingProviders"
        "src/EmbeddingProviders/ToolUp.EmbeddingProviders.Tests/ToolUp.EmbeddingProviders.Tests.fsproj"
        [ Input.Tree ]
    pack
        "EntityStores"
        "src/EntityStores/ToolUp.EntityStores.Tests/ToolUp.EntityStores.Tests.fsproj"
        (env [ "TOOLUP_TEST_POSTGRES" ])
    |> also (Site.Ci PostgresLiveJob)
    pack
        "TimeSeriesStores"
        "src/TimeSeriesStores/ToolUp.TimeSeriesStores.Tests/ToolUp.TimeSeriesStores.Tests.fsproj"
        (env [ "TOOLUP_TIMESCALE_CONN" ])
    pack
        "FeatureFlagProviders"
        "src/FeatureFlagProviders/ToolUp.FeatureFlagProviders.Tests/ToolUp.FeatureFlagProviders.Tests.fsproj"
        [ Input.Tree ]
    pack "Media" "src/Media/ToolUp.Media.Tests/ToolUp.Media.Tests.fsproj" [ Input.Tree ]
    // The knowledge chunk store: its live arm needs a server with pgvector,
    // which the `postgres-live` job provides.
    pack
        "KnowledgeStores.Postgres"
        "src/KnowledgeStores/Postgres.Tests/ToolUp.KnowledgeStores.Postgres.Tests.fsproj"
        (env [ "TOOLUP_PGVECTOR_CONNECTION_STRING" ])
    |> seed (seconds 10.)
    |> also (Site.Ci PostgresLiveJob)
    // The serverless host adapters, each driven through its public bridge
    // against a composed pipeline. The host builder reads the content root.
    pack "Hosts" "src/Hosts/ToolUp.Hosts.Tests/ToolUp.Hosts.Tests.fsproj" [ Input.Tree ]
    |> seed (seconds 10.)
    // The Docker scheduler: its wire DTOs, and the contract over a reachable engine.
    pack
        "ContainerSchedulers"
        "src/ContainerSchedulers/ToolUp.ContainerSchedulers.Tests/ToolUp.ContainerSchedulers.Tests.fsproj"
        [ Input.Tree; Input.Docker ]
    |> seed (seconds 10.)
    pack "Experiments" "src/ToolUp.Experiments.Tests/ToolUp.Experiments.Tests.fsproj" []
    |> seed (seconds 5.)
    pack "Workflow" "src/ToolUp.Workflow.Tests/ToolUp.Workflow.Tests.fsproj" []
    |> seed (seconds 5.)
    pack "Metrics" "src/Metrics/ToolUp.Metrics.Tests/ToolUp.Metrics.Tests.fsproj" []
    |> seed (seconds 5.)
    pack "Observability" "src/Observability/ToolUp.Observability.Tests/ToolUp.Observability.Tests.fsproj" [ Input.Tree ]
    |> seed (seconds 5.)
    pack
        "TelemetrySinks"
        "src/TelemetrySinks/ToolUp.TelemetrySinks.Tests/ToolUp.TelemetrySinks.Tests.fsproj"
        ([ Input.Network ] @ env [ "TOOLUP_GA4_API_SECRET"; "TOOLUP_GA4_MEASUREMENT_ID" ])
    |> seed (seconds 5.)
    pack
        "ShareTokenStoreDecorators"
        "src/ShareTokenStoreDecorators/ToolUp.ShareTokenStoreDecorators.Tests/ToolUp.ShareTokenStoreDecorators.Tests.fsproj"
        [ Input.Tree ]
    |> seed (seconds 5.)
    pack
        "RateLimit"
        "src/RateLimit/ToolUp.RateLimit.Tests/ToolUp.RateLimit.Tests.fsproj"
        ([ Input.Network ]
         @ env [ "TOOLUP_AZURE_STORAGE_CONNECTION_STRING"; "TOOLUP_REDIS_CONNECTION" ])
    |> seed (seconds 10.)
    pack
        "ContentScanners"
        "src/ContentScanners/ToolUp.ContentScanners.Tests/ToolUp.ContentScanners.Tests.fsproj"
        ([ Input.Network ] @ env [ "TOOLUP_CLAMAV_HOST"; "TOOLUP_CLAMAV_PORT" ])
    |> seed (seconds 5.)
    pack
        "OcrProviders"
        "src/OcrProviders/ToolUp.OcrProviders.Tests/ToolUp.OcrProviders.Tests.fsproj"
        ([ Input.Tree ] @ env [ "TOOLUP_TESSDATA" ])
    |> seed (seconds 5.)
    pack
        "IngestionQueues"
        "src/IngestionQueues/ToolUp.IngestionQueues.Tests/ToolUp.IngestionQueues.Tests.fsproj"
        ([ Input.Network ] @ env [ "TOOLUP_REDIS_CONNECTION" ])
    |> seed (seconds 5.)
    pack
        "EmbeddingCaches"
        "src/EmbeddingCaches/ToolUp.EmbeddingCaches.Tests/ToolUp.EmbeddingCaches.Tests.fsproj"
        ([ Input.Network ] @ env [ "TOOLUP_REDIS_CONNECTION" ])
    |> seed (seconds 5.)
    pack "ModelProviders" "src/ModelProviders/ToolUp.ModelProviders.Tests/ToolUp.ModelProviders.Tests.fsproj" [
        Input.Tree
    ]
    |> seed (seconds 20.)
    pack
        "VectorStores"
        "src/VectorStores/ToolUp.VectorStores.Tests/ToolUp.VectorStores.Tests.fsproj"
        ([ Input.Tree ]
         @ env [ "TOOLUP_HNSW_SCALE_CORPUS"; "TOOLUP_PGVECTOR_CONNECTION_STRING" ])
    |> seed (minutes 1.)
    |> also (Site.Ci PostgresLiveJob)
    pack
        "SparseIndices"
        "src/SparseIndices/ToolUp.SparseIndices.Tests/ToolUp.SparseIndices.Tests.fsproj"
        (env [ "TOOLUP_PG_FULLTEXT_CONNECTION_STRING" ])
    |> seed (seconds 5.)
    |> also (Site.Ci PostgresLiveJob)
    pack
        "FactStores"
        "src/FactStores/ToolUp.FactStores.Tests/ToolUp.FactStores.Tests.fsproj"
        ([ Input.Tree ] @ env [ "TOOLUP_TEST_POSTGRES" ])
    |> seed (seconds 20.)
    |> also (Site.Ci PostgresLiveJob)
    pack "AuthProviders" "src/AuthProviders/ToolUp.AuthProviders.Tests/ToolUp.AuthProviders.Tests.fsproj" [ Input.Tree ]
    |> seed (seconds 60.)

    // ── The legs `VerifyAll` runs beside and after the packs ───────────
    // Every `*.Tests.fsproj` is a pack row or a named exclusion. Pure file
    // reading, so it runs in every lane, `pure` included.
    leg "GateReconcile" b.GateReconcile everyLane [ Input.Tree ] |> preflight
    // The client-tier `node:test` harness; the `fable-tier` job runs the
    // same recipe on a Node-provisioned runner.
    leg "ClientTier" b.ClientTier readingLanes [ Input.Tree; Input.Node ]
    |> seed (minutes 1.5)
    |> floor' (Floor.AtLeast 100)
    |> onVerifyJob VerifyCobuildJob
    |> also (Site.Ci "fable-tier")
    |> preflight
    // Every sample builds; the Fable ones transpile in the full lane only.
    leg "Samples" b.Samples readingLanes [ Input.Tree; Input.Node ]
    |> seed (minutes 10.)
    |> onVerifyJob VerifySamplesJob
    leg "Analyzers" b.Analyzers readingLanes [ Input.Tree; Input.Git ]
    |> seed (seconds 6.)
    |> preflight
    leg "ScopeLiterals" b.ScopeLiterals readingLanes [ Input.Tree ] |> preflight
    leg "ServiceConfigFold" b.ServiceConfigFold readingLanes [ Input.Tree ]
    |> preflight
    // Prints the modules gated by the deprecated group-name fallback, or
    // "none"; the fallback and this row go together at 1.0.
    leg "DeprecatedNavGroupFallback" b.DeprecatedNavGroupFallback readingLanes [ Input.Tree ]
    |> seed (seconds 2.)
    |> preflight
    // The floors beside the published Fuaran.UI, and every solution project's
    // restore graph (its `obj/project.assets.json`, which the solution build
    // that precedes `VerifyAll` in every lane writes): the same body as the
    // `VerifyFuaranOneVersionPerFamily` target.
    leg "FuaranOneVersionPerFamily" b.FuaranOneVersionPerFamily readingLanes [ Input.Tree ]
    |> preflight
    |> prose
    // Restores the published Fuaran.UI the snapshot names from nuget.org, runs
    // the packed chart builders beside it and Fable-compiles the fact tier: the
    // full lane only. The `ReleaseChannel` row asks the same of the newest
    // published release, and refuses where this one prints UNVERIFIED.
    leg "FuaranPublishedConsumerBuild" b.FuaranPublishedConsumerBuild (set [ Lane.Full ]) [
        Input.Tree
        Input.Node
        Input.Network
    ]
    |> onVerifyJob VerifyCobuildJob
    // Restores every Fuaran pin from nuget.org and binds each resolved Fuaran
    // package's type and member references against the resolved Fuaran
    // assemblies: a pin move is gated here, in the full lane.
    leg "FuaranRuntimeBinding" b.FuaranRuntimeBinding (set [ Lane.Full ]) [ Input.Tree; Input.Network ]
    |> seed (seconds 10.)
    leg "MergeDrivers" b.MergeDrivers readingLanes [ Input.Git ]
    // Two textual checks over `src/**`, seconds each and no compile: every
    // comment's API citation resolves against `api-baselines/`, and no
    // production line discards a blob write's or delete's result. CI's
    // `source-citations` job runs them too, for its early red.
    leg "SourceCitations" b.SourceCitations readingLanes [ Input.Tree ]
    |> seed (seconds 8.)
    |> also (Site.Ci "source-citations")
    |> preflight
    leg "BlobResultsChecked" b.BlobResultsChecked readingLanes [ Input.Tree ]
    |> seed (seconds 1.)
    |> also (Site.Ci "source-citations")
    |> preflight
    // A raw control byte in a tracked `.fs` / `.fsx` / `.fsproj` / `.props` /
    // `.md` / `.json` file: the escape in a literal compiles to the same string.
    leg "RawControlBytes" b.RawControlBytes readingLanes [ Input.Tree ]
    |> seed (seconds 2.)
    |> also (Site.Ci "source-citations")
    |> preflight

    // ── Rows CI runs and `VerifyAll` does not ──────────────────────────
    // The wire layer on both hosts: the .NET pack and its Fable twin.
    elsewhere "AI.Wire" (LegKind.ExpectoPack "src/ToolUp.AI.Wire.Tests/ToolUp.AI.Wire.Tests.fsproj") [
        Site.Ci "fable-wire-smoke"
    ] []
    elsewhere "AI.Wire.Fable" (LegKind.Body b.AIWireFable) [ Site.Ci "fable-wire-smoke" ] [ Input.Tree; Input.Node ]
    |> floor' (Floor.AtLeast 1)
    // The connector mappers over one corpus, on both hosts.
    elsewhere
        "AI.Wire.Conformance"
        (LegKind.ExpectoPack "src/ToolUp.AI.Wire.Conformance/ToolUp.AI.Wire.Conformance.fsproj") [
            Site.Ci "ai-wire-conformance"
        ] []
    elsewhere "AI.Wire.Conformance.Fable" (LegKind.Body b.AIWireConformanceFable) [ Site.Ci "ai-wire-conformance" ] [
        Input.Tree
        Input.Node
    ]
    |> floor' (Floor.AtLeast 1)
    // Every in-scope `fsharp` block compiles; the corpus may only grow.
    elsewhere "DocSnippets" (LegKind.Body b.DocSnippets) [ Site.Ci "doc-snippets" ] [ Input.Tree ]
    |> floor' (Floor.HighWater "docs-snippets/corpus-floor.txt")
    // The three template gates pack a closure from source and restore the
    // rest from nuget.org. `Templates` also installs each template client's
    // npm packages and bundles it with Vite.
    elsewhere "Templates" (LegKind.Body b.Templates) [ Site.Ci "templates" ] [ Input.Tree; Input.Network; Input.Node ]
    elsewhere "PackagedModuleTemplate" (LegKind.Body b.PackagedModuleTemplate) [ Site.Ci "templates" ] [
        Input.Tree
        Input.Network
    ]
    elsewhere "DataPlatformTemplate" (LegKind.Body b.DataPlatformTemplate) [ Site.Ci "templates" ] [
        Input.Tree
        Input.Network
    ]
    // Twenty-six real-browser scenarios, and the only CI transpile of
    // `ToolUp.Offline.Client`. Eighteen of them run the HelloWorld sample's
    // server and client (samples/HelloWorld, under `samples/**`) and open
    // the shell's tree surfaces in it. The floor is exact: each scenario is
    // expensive, so losing one silently is what it must catch. It counts
    // the passed cases, which are the twenty-six and the registration guard's two.
    elsewhere "BrowserSmoke" (LegKind.Body b.BrowserSmoke) [ Site.Ci "browser-smoke" ] [
        Input.Tree
        Input.Node
        Input.Browser
        Input.Env "TOOLUP_BROWSER_SMOKE_SKIP_INSTALL"
    ]
    |> floor' (Floor.Exactly 28)
    // The two measured gates: each script measures, then runs the SDK's
    // deciding target over the committed budget file.
    elsewhere "PerfBudget" (LegKind.Script "dev-scripts/perf-budget-gate.ps1") [ Site.Ci "perf-budget" ] [
        Input.Tree
        Input.Node
    ]
    elsewhere "CoreWebVitals" (LegKind.Script "dev-scripts/cwv-budget-gate.ps1") [] [
        Input.Tree
        Input.Node
        Input.Browser
    ]
    // The proof leg (`proofs.yml`): the pinned prover, the extraction diff
    // and the differential hosts, each host's case floor read from the
    // claims registry.
    elsewhere "Proofs" (LegKind.Script "proofs/check.ps1") [ Site.Ci "proofs" ] [ Input.Tree; Input.Network ]
    |> floor' (Floor.FromRegistry "proofs.json")

    // ── Rows the release workflow runs ─────────────────────────────────
    elsewhere "SemVerBump" (LegKind.Body b.SemVerBump) [ Site.Release ] [ Input.Git ]
    // Beside the tag, the packed tree run beside the newest published Fuaran.UI.
    elsewhere "ReleaseChannel" (LegKind.Body b.ReleaseChannel) [ Site.Release ] [
        Input.Git
        Input.Tree
        Input.Node
        Input.Network
    ]
    elsewhere "PublishedPackages" (LegKind.Body b.PublishedPackages) [ Site.Release ] [ Input.Network ]
]

// ─── The held lists, read from the record ───────────────────────────

/// `gate-exceptions.json` at the root of this repository: the lists below
/// are its sections. An unreadable record leaves them empty and is reported
/// by `recordFindings`, which the `GateReconcile` leg and `Gate --check` hold.
let private held = GateExceptions.load __SOURCE_DIRECTORY__

let private heldRows (name: string) =
    match held with
    | Ok record -> GateExceptions.section name record
    | Error _ -> []

/// The test projects `VerifyAll` deliberately does not run as
/// packs, each with the runner that does run it or the input it needs: the
/// record's `GateReconcile` section. The `GateReconcile` leg is red for any
/// test project (in the solution, or on disk under `src/`, `tests/`, `tools/`)
/// that is neither a pack row of `rows` nor named there, and for an entry
/// there that names nothing.
let exclusions: Gate.Exclusion list =
    heldRows GateExceptions.TestProjectsSection
    |> List.map (fun r -> Gate.exclude r.Path r.Reason)

/// The `checks.yml` jobs that are not rows, each with why: a lint or
/// workflow coordination job with no driver target behind it.
let ciOnlyJobs: (string * string) list = [
    GateCheckJob,
    "skips re-running on push to main when a green branch run already covered the exact git tree; no driver target"
    "spdx-headers", "a shell lint over the Fable-packed sources' headers; no driver target"
    "fantomas", "the formatter's own `--check`, which `verify.ps1` also runs"
    "dco", "a commit-message lint; PR only, since direct-to-main is this repo's integration path"
    VerifyAllJob,
    "aggregates the parallel verify-platform, verify-packs, verify-samples and verify-cobuild jobs under one required status check"
    "coverage-map", "commits the coverage map `verify-platform` records on the weekly schedule; no driver target"
]

/// What a job's "Gates?" column says when it is not simply `yes`.
let jobNotes: (string * string) list = [
    "dco", "PR only"
    "perf-budget", "runs; not yet a required check"
    PostgresLiveJob, "runs; not yet a required check"
    "coverage-map", "schedule only; never a check"
]

// ─── Reads over the rows ─────────────────────────────────────────────

/// The rows `VerifyAll` runs in the full lane, locally.
let localRows (rows: GateLeg<Lane> list) =
    rows
    |> List.filter (fun r -> Set.contains Site.Local r.Where && Set.contains Lane.Full r.Lanes)

/// Budget of the full lane: the sum over its rows that carry one.
let fullBudget (rows: GateLeg<Lane> list) : TimeSpan =
    localRows rows |> List.choose _.Budget |> List.fold (+) TimeSpan.Zero

/// The FAKE target that runs a `Body` row on its own: `Verify<Name>`.
let target (row: GateLeg<Lane>) = "Verify" + row.Name

/// The targets `VerifyGate` serialises: `VerifyAll`, and every `Body` row
/// that reads the tree for longer than a minute — the runs that thrash
/// when two worktrees start them at once.
let gatedTargets (rows: GateLeg<Lane> list) : Set<string> =
    rows
    |> List.filter (fun r ->
        List.contains Input.Tree r.Reads
        && (match r.Kind, r.Budget with
            | LegKind.Body _, Some b -> b > TimeSpan.FromMinutes 1.
            | _ -> false))
    |> List.map target
    |> Set.ofList
    |> Set.add "VerifyAll"
    |> Set.add "VerifySelected"

/// The job ids a row runs under.
let jobsOf (row: GateLeg<Lane>) =
    row.Where
    |> Set.toList
    |> List.choose (function
        | Site.Ci job -> Some job
        | Site.Local
        | Site.Release -> None)

/// The named `VerifyAll` row subsets, derived from the manifest's CI sites:
/// one subset per parallel `VerifyAll` job, holding the `Local` full-lane
/// rows whose `Where` carries that job.
let verifyAllSubsets (rows: GateLeg<Lane> list) : (string * string list) list =
    verifyAllSubsetJobs
    |> List.map (fun (job, subset) ->
        let names =
            localRows rows
            |> List.filter (fun r -> Set.contains (Site.Ci job) r.Where)
            |> List.map _.Name

        subset, names)

/// The manifest's `EXPECTED_PACKS` floor for each parallel `VerifyAll` job.
let verifyAllJobFloors (rows: GateLeg<Lane> list) : (string * int) list =
    verifyAllSubsetJobs |> List.map (fun (job, _) -> job, Gate.ciFloor job rows)

/// The text a workflow job that runs `row` must carry: `VerifyAll --subset <name>`
/// for the parallel `VerifyAll` subset jobs, else the row's own target,
/// `Gate --run <Name>`, the script path or the pack's project path.
let runTokens (job: string) (row: GateLeg<Lane>) : string list = [
    match verifyAllSubsetJobs |> List.tryFind (fst >> (=) job) with
    | Some(_, subset) when Set.contains Site.Local row.Where -> sprintf "VerifyAll --subset %s" subset
    | _ -> ()

    "Gate --run " + row.Name

    match row.Kind with
    | LegKind.Body _ -> target row
    | LegKind.Script path -> path
    | LegKind.ExpectoPack project -> project
]

let private jobLine = Regex(@"^  (?<id>[A-Za-z0-9_.-]+):\s*$")

/// The job ids a workflow text declares under `jobs:`, in order — not the
/// `on:` block's triggers, which sit at the same indentation.
let jobIds (workflowText: string) : string list =
    workflowText.Replace("\r\n", "\n").Split('\n')
    |> Array.skipWhile (fun line -> line.TrimEnd() <> "jobs:")
    |> Array.choose (fun line ->
        let m = jobLine.Match line
        if m.Success then Some m.Groups["id"].Value else None)
    |> List.ofArray

let private expectedPacks = Regex(@"EXPECTED_PACKS:\s*(\d+)")

/// The lines of `workflowText`, each with the job block it lies in.
let private linesByJob (workflowText: string) : (string option * string) list =
    let lines = workflowText.Replace("\r\n", "\n").Split('\n') |> List.ofArray

    let step (inJobs, job) (line: string) =
        if not inJobs then
            (None, line), (line.TrimEnd() = "jobs:", None)
        else
            let m = jobLine.Match line
            let job = if m.Success then Some m.Groups["id"].Value else job
            (job, line), (true, job)

    lines |> List.mapFold step (false, None) |> fst

/// The first match of `pattern` inside the block of `job`.
let private matchInJob (pattern: Regex) (job: string) (workflowText: string) : Match option =
    linesByJob workflowText
    |> List.tryPick (fun (at, line) ->
        let m = pattern.Match line
        if at = Some job && m.Success then Some m else None)

/// `workflowText` with every line `pattern` matches inside a job of
/// `rendered` rewritten to that job's text.
let private renderInJobs (pattern: Regex) (rendered: Map<string, string>) (workflowText: string) : string =
    linesByJob workflowText
    |> List.map (fun (at, line) ->
        match at |> Option.bind (fun job -> Map.tryFind job rendered) with
        | Some text when pattern.IsMatch line -> pattern.Replace(line, text, 1)
        | _ -> line)
    |> String.concat (if workflowText.Contains "\r\n" then "\r\n" else "\n")

/// The `EXPECTED_PACKS` value declared inside one named job block of a
/// `checks.yml` text, if present.
let readJobExpectedPacks (job: string) (workflowText: string) : int option =
    matchInJob expectedPacks job workflowText
    |> Option.map (fun m -> int m.Groups[1].Value)

/// Rewrite the `EXPECTED_PACKS` line inside each named job block in
/// `workflowText` to its manifest floor.
let renderJobExpectedPacks (floors: (string * int) list) (workflowText: string) : string =
    let rendered =
        floors
        |> List.map (fun (job, floor) -> job, sprintf "EXPECTED_PACKS: %d" floor)
        |> Map.ofList

    renderInJobs expectedPacks rendered workflowText

/// Each `VerifyAll` job that runs a sharded row, with its shard count: the
/// job is a matrix with one leg per shard.
let shardedJobs (rows: GateLeg<Lane> list) : (string * int) list = [
    for job, _ in verifyAllSubsetJobs do
        for declared in shardedRows do
            if
                rows
                |> List.exists (fun r -> r.Name = declared.Row && Set.contains (Site.Ci job) r.Where)
            then
                job, declared.Count
]

/// The matrix line of a sharded job.
let private shardMatrix = Regex(@"^(\s*)shard: \[[^\]]*\]")

let private shardMatrixOf (count: int) =
    sprintf "shard: [%s]" ([ 1..count ] |> List.map string |> String.concat ", ")

/// Rewrite each sharded job's matrix in `workflowText` to one leg per shard.
let renderJobShards (jobs: (string * int) list) (workflowText: string) : string =
    let rendered =
        jobs
        |> List.map (fun (job, count) -> job, "$1" + shardMatrixOf count)
        |> Map.ofList

    renderInJobs shardMatrix rendered workflowText

let private requiredJobs = Regex(@"required_jobs='(\[[^']*\])'")

/// What is wrong with `checks.yml` as the runner of `jobs`' shards: a matrix
/// that is not one leg per shard, and a leg missing from the jobs `gate-check`
/// requires of a run before it lets a landing skip its own. A matrix leg
/// reports as `<job> (<shard>)`, never as the bare job name.
let shardJobFindings (jobs: (string * int) list) (workflowText: string) : string list = [
    let required =
        match matchInJob requiredJobs GateCheckJob workflowText with
        | None -> []
        | Some m -> Text.Json.JsonSerializer.Deserialize<string[]> m.Groups[1].Value |> List.ofArray

    for job, count in jobs do
        match matchInJob shardMatrix job workflowText with
        | Some m when m.Value.Trim() = shardMatrixOf count -> ()
        | Some m ->
            sprintf "checks.yml job `%s` declares `%s`; its row runs as `%s`" job (m.Value.Trim()) (shardMatrixOf count)
        | None -> sprintf "checks.yml job `%s` declares no shard matrix; its row runs as `%s`" job (shardMatrixOf count)

        for shard in 1..count do
            let leg = sprintf "%s (%d)" job shard

            if not (List.contains leg required) then
                sprintf "gate-check's required_jobs does not name `%s`, so a run without it would excuse a landing" leg

        if List.contains job required then
            sprintf
                "gate-check's required_jobs names `%s`, which no job reports as: its legs are `%s (<shard>)`"
                job
                job
]

// ─── The CI table in CLAUDE.md ───────────────────────────────────────

[<Literal>]
let CiTableBegin = "<!-- gate-manifest:ci-table:begin -->"

[<Literal>]
let CiTableEnd = "<!-- gate-manifest:ci-table:end -->"

let private inputName (input: Input) =
    match input with
    | Input.Tree -> "Tree"
    | Input.Git -> "Git"
    | Input.Node -> "Node"
    | Input.Browser -> "Browser"
    | Input.Docker -> "Docker"
    | Input.Network -> "Network"
    | Input.Env name -> "Env " + name

/// A row's inputs for a table cell: the kinds by name, the variables as a count.
let readsCell (reads: Input list) =
    let kinds =
        reads
        |> List.filter (function
            | Input.Env _ -> false
            | _ -> true)
        |> List.map inputName

    let envs =
        reads
        |> List.filter (function
            | Input.Env _ -> true
            | _ -> false)
        |> List.length

    match kinds, envs with
    | [], 0 -> "—"
    | ks, 0 -> String.concat ", " ks
    | ks, n -> String.concat ", " (ks @ [ sprintf "%d env var(s)" n ])

/// The table, one line per job in `jobs` order (the workflow's), rendered
/// from `Where`. Generated into `CLAUDE.md` between the markers by
/// `Gate --render` and held there by `GateManifestTests`.
let ciTable (jobs: string list) (rows: GateLeg<Lane> list) : string list =
    let note job =
        jobNotes
        |> List.tryFind (fst >> (=) job)
        |> Option.map snd
        |> Option.defaultValue "yes"

    [
        "| Job | Rows of the gate manifest it runs | Reads | Gates? |"
        "|---|---|---|---|"
        for job in jobs do
            let mine = rows |> List.filter (fun r -> Set.contains (Site.Ci job) r.Where)

            match mine, ciOnlyJobs |> List.tryFind (fst >> (=) job) with
            | [], Some(_, reason) -> sprintf "| `%s` | — (CI-only: %s) | — | %s |" job reason (note job)
            | [], None -> sprintf "| `%s` | — (NOT IN THE MANIFEST) | — | %s |" job (note job)
            | mine, _ ->
                let names =
                    match verifyAllSubsetJobs |> List.tryFind (fst >> (=) job) with
                    | Some(_, subset) ->
                        let legs =
                            shardedJobs rows
                            |> List.tryFind (fst >> (=) job)
                            |> Option.map (snd >> sprintf ", one matrix leg per shard of %d")
                            |> Option.defaultValue ""

                        sprintf
                            "%d row(s) (`VerifyAll --subset %s`%s): %s"
                            mine.Length
                            subset
                            legs
                            (mine |> List.map _.Name |> String.concat ", ")
                    | None -> mine |> List.map _.Name |> String.concat ", "

                let reads = mine |> List.collect _.Reads |> List.distinct
                sprintf "| `%s` | %s | %s | %s |" job names (readsCell reads) (note job)
    ]

/// `text` with the region between the markers replaced by `lines`; `None`
/// when the markers are missing or out of order.
let spliceRegion (beginMarker: string) (endMarker: string) (lines: string list) (text: string) : string option =
    let b = text.IndexOf(beginMarker, StringComparison.Ordinal)
    let e = text.IndexOf(endMarker, StringComparison.Ordinal)

    if b < 0 || e < 0 || e < b then
        None
    else
        let head = text.Substring(0, b + beginMarker.Length)
        let tail = text.Substring e
        Some(head + "\n" + String.concat "\n" lines + "\n" + tail)

/// The lines currently between the markers, trimmed of the blank edges.
let regionLines (beginMarker: string) (endMarker: string) (text: string) : string list option =
    let b = text.IndexOf(beginMarker, StringComparison.Ordinal)
    let e = text.IndexOf(endMarker, StringComparison.Ordinal)

    if b < 0 || e < 0 || e < b then
        None
    else
        text.Substring(b + beginMarker.Length, e - b - beginMarker.Length).Replace("\r\n", "\n").Trim('\n').Split('\n')
        |> List.ofArray
        |> Some

// ─── What the gate reads ─────────────────────────────────────────────
//
// `gate-reads.json` at the repository root is the record the landing
// tooling reads to decide whether a commit on `main` owes a re-gate: the
// .NET default (sources, tests, proofs, build and project files, the
// formatter's configuration, the gate script) plus the record's `reads`
// is the gate's input set, and everything outside it is gate-inert. It is
// a RENDER of the declarations below: `Gate --render` writes it, and both
// `Gate --check` and the `GateReconcile` row are red when the file on disk
// is not the render. It is CHECKED, not trusted: `GateReadsCensusTests`
// fails by name for a file the suite's sources or project files name that
// is in neither `reads` nor `notRead`, and for a tracked project that
// `builds` does not reach and `notBuilt` does not name.
//
// A row's `Reads` says which KIND of input it depends on (`Input.Tree`);
// these lists say which non-code files of the tree. `reads` describes the
// gate `verify.ps1` runs (its own steps and the rows `VerifyAll` runs in
// the full lane). The rows only CI runs are the record's `ciOnly` legs
// (`ciOnlyLegs`), each with the files it reads (`ciOnlyReads`): a landing
// on the local gate did not run them, and the record lets it say which.

/// The record's file name, at the repository root.
let GateReadsFile = "gate-reads.json"

/// The `kind` the record carries.
let GateReadsKind = "gateReads"

/// Does `spec` cover the repo-relative `path`? The record's grammar: a spec
/// with no `*` names a file or a directory (and everything beneath it); a
/// spec with wildcards is a glob in which `**` crosses `/` and `*` does not.
/// Case-sensitive, because folding case only ever widens the inert set.
let specCovers (spec: string) (path: string) : bool =
    let s = spec.Trim().Replace('\\', '/').Trim('/')
    let p = path.Trim().Replace('\\', '/').TrimStart('/')

    if s = "" || p = "" then
        false
    elif not (s.Contains "*") then
        p = s || p.StartsWith(s + "/", StringComparison.Ordinal)
    else
        let pattern =
            Regex.Escape(s).Replace(@"\*\*", "\u0001").Replace(@"\*", "[^/]*").Replace("\u0001", ".*")

        Regex.IsMatch(p, "^" + pattern + "$")

/// What `verify.ps1`'s own steps read beyond the .NET default, before any
/// row runs: the tool manifest `dotnet tool restore` resolves (at the root,
/// not under `.config/`), the files `Directory.Build.props` packs beside
/// every project, and the template files `ToolUp.Cli` embeds.
let stepReads: (string * string list) list = [
    "tool restore", [ "dotnet-tools.json" ]
    "build",
    [
        "README.md"
        "icon.png"
        "templates/platformsdk-docker/**"
        "templates/platformsdk-k8s/**"
    ]
]

/// The non-code files each row's sources open from the real repository,
/// beyond the .NET default. Keyed by row name; a key names a row
/// `VerifyAll` runs in the full lane, and that row reads the tree.
let rowReads: (string * string list) list = [
    // The fitness sweeps enumerate the checkout through
    // `git ls-files --exclude-standard`, which reads every ignore file, and
    // open only F# sources and project files. The documents are the ones the
    // `prose` lane's lists of this pack open (`proseListReads`).
    "Platform",
    [
        ".gitignore"
        "**/.gitignore"
        "CHANGELOG.md"
        "CLAUDE.md"
        "CONTRIBUTING.md"
        "DRAFT-NOTES.md"
        "README.md"
        "SECURITY.md"
        "api-baselines/**"
        "composition-baselines/**"
        "dev-scripts/merge-baselines.ps1"
        "docs/**"
        "release-notes/**"
        "docs/interplatform/cross-runtime/**"
        "docs/operations/env-vars.md"
        "docs/platform/events.md"
        "docs/platform/remoting-decoder-algebra.md"
        "docs/platform/trust-boundaries.md"
        "docs/rag/api-reference.md"
        "docs/reference/audit-event-reference.md"
        "docs/reference/config-reference.md"
        "docs/reference/toolup.config.schema.json"
        "projections.json"
        "samples/**"
        "spec/**"
    ]
    // The publication-boundary sweep reads a declared surface, not the
    // whole tracked set: `docs/**`, `samples/**`, the root README,
    // CONTRIBUTING and SECURITY, and the packable projects' sources and
    // READMEs under `src/` (a default input). So it records those, not `**`.
    "Platform.Remoting",
    [
        "CONTRIBUTING.md"
        "README.md"
        "SECURITY.md"
        "client-styling/fuaran-bridge.css"
        "docs/**"
        "samples/**"
        "spec/**"
    ]
    "Platform.PublicApi", [ "api-baselines/**" ]
    "Platform.Build",
    [
        ".github/workflows/checks.yml"
        ".github/workflows/proofs.yml"
        ".github/workflows/publish-nuget.yml"
        "CHANGELOG.md"
        "CLAUDE.md"
        "DRAFT-NOTES.md"
        "api-baselines/**"
        "build-census.json"
        "dev-scripts/cwv-budget-gate.ps1"
        "dev-scripts/perf-budget-gate.ps1"
        "docs/migrations/**"
        "feliz-census.json"
        "fuaran-ui-floors.json"
        "gate-exceptions.json"
        "perf-budgets.json"
        "proofs.json"
        "release-channel.json"
        "release-notes/**"
        "sample-exclusions.json"
        "samples/PublicSite/cwv-budget.json"
        "templates/*/.config/dotnet-tools.json"
        "v1-readiness.json"
        "version-groups.json"
    ]
    // The test projects that are not packs, the census's settled files and
    // unbuilt projects, and the temp-hygiene allowance: the record's
    // `GateReconcile`, `notRead`, `notBuilt` and `TempHygiene` sections.
    "GateReconcile", [ "gate-exceptions.json" ]
    // The held counts its scan excuses and the blob-download callers: the
    // record's `VerifyScopeLiterals` and `VerifyBlobDownloads` sections.
    "ScopeLiterals", [ "gate-exceptions.json" ]
    // The declared Fuaran leads it holds the floors against.
    "FuaranOneVersionPerFamily", [ "docs/platform/open-core-boundary.md" ]
    "Samples", [ "sample-exclusions.json"; "samples/**" ]
    // The surface every citation resolves against.
    "SourceCitations", [ "api-baselines/**" ]
]

/// The record's `ciOnly` legs: the rows CI runs and `VerifyAll` never does,
/// each a row whose sites name a CI job and not `Local`. A release-only row
/// and a row with no site are not legs, since no CI job runs them. A CI job
/// that arms, on a row `VerifyAll` runs, what the local lane leaves pending
/// (`postgres-live` on the Postgres lists, `cloud-parity` on the emulator
/// legs) is not a leg either: its row is local, and the manifest holds no
/// mark that tells the arming job from one that merely repeats the row.
let ciOnlyLegs (rows: GateLeg<Lane> list) : GateLeg<Lane> list =
    rows
    |> List.filter (fun r ->
        not (Set.contains Site.Local r.Where)
        && r.Where
           |> Set.exists (function
               | Site.Ci _ -> true
               | Site.Local
               | Site.Release -> false))

/// How a leg runs locally, as the record's `command` gives it.
let ciOnlyCommand (row: GateLeg<Lane>) =
    "dotnet run --project Build.fsproj -- Gate --run " + row.Name

/// The files each CI-only leg reads beyond what every gate compiles: its own
/// project, harness, corpus, floor, script and the documents or scaffolds it
/// opens, in the record's grammar (`specCovers`). Keyed by row name; a key
/// names a leg of `ciOnlyLegs`. `GateReadsCensusTests` holds each pack's and
/// script's list to the files its project includes and to the script itself;
/// a `Body` row's code sits in the driver among every other target's, so its
/// list is reviewed by hand rather than seen by the census.
let ciOnlyReads: (string * string list) list = [
    "AI.Wire",
    [
        "src/AIProviders/*/*.Wire.fs"
        "src/ToolUp.AI.Wire.Tests/**"
        "src/ToolUp.AI.Wire/**"
        "src/ToolUp.Platform.Tests/Support/TestRegistrationGuard.fs"
    ]
    "AI.Wire.Fable",
    [
        "src/AIProviders/*/*.Wire.fs"
        "src/ToolUp.AI.Wire.Fable.Tests/**"
        "src/ToolUp.AI.Wire.Tests/*WireFixtures.fs"
        "src/ToolUp.AI.Wire/**"
    ]
    "AI.Wire.Conformance",
    [
        "src/AIProviders/*/*.Wire.fs"
        "src/ToolUp.AI.Wire.Conformance/**"
        "src/ToolUp.AI.Wire.Tests/*WireFixtures.fs"
        "src/ToolUp.AI.Wire/**"
    ]
    "AI.Wire.Conformance.Fable",
    [
        "src/AIProviders/*/*.Wire.fs"
        "src/ToolUp.AI.Wire.Conformance/**"
        "src/ToolUp.AI.Wire.Tests/*WireFixtures.fs"
        "src/ToolUp.AI.Wire/**"
    ]
    // The fenced blocks of the documentation roots and the packed READMEs
    // and guides, the snippet project with its floor and drift files, and
    // the surface a fragment's names are held to.
    "DocSnippets",
    [
        "api-baselines/**"
        "docs-snippets/**"
        "docs/**"
        "src/**/README.md"
        "src/**/TECHNICAL_GUIDE.md"
        "src/ToolUp.Platform/technical-guide/**"
    ]
    // Every scaffold, the styling drift check and its canonical sources, the
    // SDK client contract the template clients are held to and the shell's
    // mount id.
    "Templates",
    [
        "TemplateGatePackages.fs"
        "client-styling/**"
        "samples/MinimalClient/package.json"
        "samples/MinimalClient/vite.config.mts"
        "src/ToolUp.Platform.Client/Client/SDK.Client.fs"
        "templates/**"
    ]
    "PackagedModuleTemplate", [ "TemplateGatePackages.fs"; "templates/platformsdk-module-packaged/**" ]
    "DataPlatformTemplate", [ "TemplateGatePackages.fs"; "templates/platformsdk-dataplatform/**" ]
    "BrowserSmoke",
    [
        "samples/HelloWorld/**"
        "src/ToolUp.Offline.Client/**"
        "tests/BrowserSmoke/**"
    ]
    // The script's defaults: the budget file, the server and client samples
    // it measures and the load harness.
    "PerfBudget",
    [
        "dev-scripts/perf-budget-gate.ps1"
        "perf-budgets.json"
        "samples/MinimalApp/**"
        "samples/MinimalClient/**"
        "src/ToolUp.RAG.Benchmarks/**"
    ]
    "Proofs", [ "proofs.json"; "proofs/**" ]
]

/// What a leg with no `ciOnlyReads` declaration reads: everything. Honest,
/// and it names the leg on every landing until its list is declared.
let ciOnlyFallbackReads = [ "**" ]

/// The record's `ciOnly`: each leg of `rows` with its command and its reads,
/// in row order, the reads sorted ordinally.
let ciOnly (rows: GateLeg<Lane> list) : (string * string * string list) list =
    ciOnlyLegs rows
    |> List.map (fun r ->
        let reads =
            match ciOnlyReads |> List.tryFind (fst >> (=) r.Name) with
            | Some(_, reads) -> reads
            | None -> ciOnlyFallbackReads

        r.Name, ciOnlyCommand r, reads |> List.distinct |> List.sortWith (fun a b -> String.CompareOrdinal(a, b)))

/// Paths the census flags (a source names them) that the gate does not
/// read, each with why: the record's `notRead` section. Read by the census
/// only: a `notRead` entry never widens what the landing tooling treats as
/// inert.
let notRead: (string * string) list =
    heldRows GateExceptions.NotReadSection |> List.map (fun r -> r.Path, r.Reason)

/// What the gate BUILDS, as the record's `builds`: the solution
/// `verify.ps1` builds, the driver every row runs through, and each sample
/// the `Samples` leg builds one at a time (the samples are outside the
/// solution). The landing tooling takes the closure of these over solution
/// membership and `ProjectReference`; `GateReadsCensusTests` holds the
/// samples here to the ones `SampleGate` builds, and fails for a tracked
/// project that is neither reached from here nor in `notBuilt`.
let builds: string list = [
    "ToolUp.Forge.sln"
    "Build.fsproj"
    "samples/FormsAndAI/src/FormsAndAI.Server/FormsAndAI.Server.fsproj"
    "samples/HelloWorld-AOT/HelloWorld.AOT.Contract/HelloWorld.AOT.Contract.fsproj"
    "samples/HelloWorld-AOT/HelloWorld.AOT/HelloWorld.AOT.fsproj"
    "samples/HelloWorld/HelloWorld.Client/HelloWorld.Client.fsproj"
    "samples/HelloWorld/HelloWorld.Module/HelloWorld.Module.fsproj"
    "samples/HelloWorld/HelloWorld.Server/HelloWorld.Server.fsproj"
    "samples/MinimalApp/src/MinimalApp.Server/MinimalApp.Server.fsproj"
    "samples/MinimalClient/MinimalClient.fsproj"
    "samples/MixedMode/src/Client/Client.fsproj"
    "samples/MixedMode/src/Server/Server.fsproj"
    "samples/ModelViewerDemo/ModelViewerDemo.fsproj"
    "samples/MultiSitePublic/MultiSitePublic.fsproj"
    "samples/NativeClient/NativeClient.fsproj"
    "samples/PrerenderApp/Build.fsproj"
    "samples/PrerenderApp/src/Client/Client.fsproj"
    "samples/PrerenderApp/src/Server/Server.fsproj"
    "samples/PrerenderApp/src/Shared/Shared.fsproj"
    "samples/ProviderProfileBYOK/src/ProviderProfileBYOK.Client/ProviderProfileBYOK.Client.fsproj"
    "samples/ProviderProfileBYOK/src/ProviderProfileBYOK.Server/ProviderProfileBYOK.Server.fsproj"
    "samples/PublicSite/PublicSite.fsproj"
    "samples/PublicSiteWithModules/PublicSiteWithModules.fsproj"
    "samples/ToyTreeBinding/ToyTreeBinding.fsproj"
]

/// The projects the gate deliberately does not build, each with why: a path
/// or a glob in the record's grammar (`specCovers`), from the record's
/// `notBuilt` section. A row naming a test project `exclusions` names leaves
/// its reason out and takes that one: one statement of why the gate leaves
/// it alone, not two. Read by the landing tooling's coverage check, which
/// refuses a landing into this repository while a tracked project is neither
/// built nor named here.
let notBuilt: (string * string) list =
    heldRows GateExceptions.NotBuiltSection
    |> List.map (fun r ->
        match r.Reason, exclusions |> List.tryFind (fun e -> e.Project = r.Path) with
        | "", Some e -> r.Path, e.Reason
        | reason, _ -> r.Path, reason)

/// The held-list records, each with the rows whose `rowReads` name it: the
/// legs a landing that changes only that record owes, rendered as the
/// record's `records`.
let records = [ GateExceptions.FileName; GateExceptions.SampleExclusionsFile ]

/// Each record of `records` with the keys of `reads` that name it, sorted.
let recordLegsOf (reads: (string * string list) list) : (string * string list) list =
    records
    |> List.map (fun record ->
        record,
        reads
        |> List.filter (fun (_, specs) -> specs |> List.exists (fun s -> specCovers s record))
        |> List.map fst
        |> List.sortWith (fun a b -> String.CompareOrdinal(a, b)))

let recordLegs () = recordLegsOf rowReads

/// Why the held-list records cannot stand: one that does not read (it is
/// missing, is not JSON, or a section or row is malformed, each naming the
/// file and the row), and a `notBuilt` row that leaves its reason out without
/// naming a test project `exclusions` names. Empty when both stand.
let recordFindings: string list = [
    match held with
    | Error e -> yield e
    | Ok _ -> ()
    match GateExceptions.loadSampleExclusions __SOURCE_DIRECTORY__ with
    | Error e -> yield e
    | Ok _ -> ()
    for path, reason in notBuilt do
        if reason = "" then
            yield
                sprintf
                    "%s: notBuilt row `%s` has no `reason` and names no %s project to take one from"
                    GateExceptions.FileName
                    path
                    GateExceptions.TestProjectsSection
]

/// The record's `reads`: the union of the step and row declarations, each
/// entry dropped when another glob in the set already covers it, sorted
/// ordinally.
let gateReads () : string list =
    let all = (stepReads @ rowReads) |> List.collect snd |> List.distinct

    all
    |> List.filter (fun p -> not (all |> List.exists (fun s -> s <> p && s.Contains "*" && specCovers s p)))
    |> List.sortWith (fun a b -> String.CompareOrdinal(a, b))

/// The paths the landing tooling treats as gate inputs for any repository
/// that carries the record, before the record's own `reads`: sources,
/// tests, proofs, every build and project file, the tool manifest under
/// `.config/`, the formatter's configuration and the gate script. The census
/// asks only about files outside it, and the `prose` lane never covers a
/// path inside it. A spec missing here makes the census stricter and the
/// `prose` lane looser, so the copy errs wide.
let dotnetDefault = [
    "src/**"
    "tests/**"
    "proofs/**"
    ".config/**"
    "*.slnx"
    "**/*.slnx"
    "*.sln"
    "**/*.sln"
    "*.fsproj"
    "**/*.fsproj"
    "*.csproj"
    "**/*.csproj"
    "*.props"
    "**/*.props"
    "*.targets"
    "**/*.targets"
    "*.fs"
    "**/*.fs"
    "*.fsi"
    "**/*.fsi"
    "*.fsx"
    "**/*.fsx"
    "*.cs"
    "**/*.cs"
    "**/packages.lock.json"
    "global.json"
    "nuget.config"
    "NuGet.config"
    "NuGet.Config"
    ".editorconfig"
    "**/.editorconfig"
    ".fantomasignore"
    ".gitattributes"
    "verify.ps1"
    "run.ps1"
    GateReadsFile
]

// ─── The `prose` lane: what it runs and what it covers ───────────────
//
// A commit that changes only forge's prose is held to the rows that open
// prose: `verify.ps1`'s steps (the build packs the root README), the
// Platform family's lists that read a document, the Platform.Build pack and the
// `FuaranOneVersionPerFamily` leg. `proseCovers` is what the lane covers, and
// `proseFindings` refuses a cover that a row outside the lane also reads,
// so the lane's verdict over a covered path is the full lane's.

/// The paths of `reads` the `prose` lane covers: a commit touching only
/// these (and no `.NET` default input) is judged by the prose rows alone.
/// `samples/**` is not one: the `Samples` leg builds every sample from it.
let proseCovers = [
    "CHANGELOG.md"
    "CLAUDE.md"
    "CONTRIBUTING.md"
    "DRAFT-NOTES.md"
    "README.md"
    "SECURITY.md"
    "docs/**"
    "release-notes/**"
]

/// What each list of `TestLane.Lists.proseNames` opens, from its row's
/// `rowReads`. A Platform-family pack runs only these lists in the lane, so
/// its other reads are outside the lane.
let proseListReads: (string * string list) list = [
    // The retired-switch sweep opens every file of the checkout.
    "Platform/ToolUp.Platform.Tests.InProcess.ArchitectureFitnessTests.tests",
    [
        "CHANGELOG.md"
        "CLAUDE.md"
        "CONTRIBUTING.md"
        "DRAFT-NOTES.md"
        "README.md"
        "SECURITY.md"
        "docs/**"
        "release-notes/**"
    ]
    "Platform/ToolUp.Platform.Tests.InProcess.AuditEventRegistryTests.tests",
    [ "docs/platform/events.md"; "docs/reference/audit-event-reference.md" ]
    "Platform/ToolUp.Platform.Tests.InProcess.ConfigReferenceTests.tests",
    [
        "docs/operations/env-vars.md"
        "docs/reference/config-reference.md"
        "docs/reference/toolup.config.schema.json"
    ]
    "Platform/ToolUp.Platform.Tests.InProcess.CrossRuntimeFederationConformanceTests.tests",
    [ "docs/interplatform/cross-runtime/**" ]
    "Platform/ToolUp.Platform.Tests.InProcess.SparseIndexCompositionTests.tests", [ "docs/rag/api-reference.md" ]
    "Platform/ToolUp.Platform.Tests.InProcess.TrustBoundaryTests.tests",
    [
        "docs/platform/remoting-decoder-algebra.md"
        "docs/platform/trust-boundaries.md"
    ]
    "Platform.Remoting/ToolUp.Platform.Tests.InProcess.OpenCoreVocabularyNeutralityTests.tests",
    [ "CONTRIBUTING.md"; "README.md"; "SECURITY.md"; "docs/**"; "samples/**" ]
]

let private rowOfList (unit': string) = unit'.Substring(0, unit'.IndexOf '/')

/// The `prose` lane's units in the record's vocabulary: `<row>/<list>` for a
/// list of a Platform-family pack, the bare row name for a row it runs whole.
let proseUnits (rows: GateLeg<Lane> list) : string list =
    let filtered = TestLane.Lists.proseNames |> List.map rowOfList |> set

    TestLane.Lists.proseNames
    @ (localRows rows
       |> List.filter (fun r -> Set.contains Lane.Prose r.Lanes && not (filtered.Contains r.Name))
       |> List.map _.Name)

/// The reads of `row` the `prose` lane does not run: none for a row it runs
/// whole, the reads no kept list opens for a Platform-family pack, and every
/// read of a row outside the lane.
let private outsideProse (row: GateLeg<Lane>) (reads: string list) : string list =
    let lists = proseListReads |> List.filter (fun (u, _) -> rowOfList u = row.Name)

    if not (Set.contains Lane.Prose row.Lanes) then
        reads
    elif lists.IsEmpty then
        []
    else
        let kept = lists |> List.collect snd
        reads |> List.filter (fun r -> not (List.contains r kept))

let private overlaps (a: string) (b: string) = specCovers a b || specCovers b a

/// Why the `prose` lane is not sound: a cover that is not in `reads`, a
/// cover a read outside the lane overlaps, a list named on one side of the
/// lane's two declarations and not the other, a list's read its row does
/// not declare, and a lane row of the Platform family that keeps no list.
/// Empty when the lane's verdict over every covered path is the full lane's.
let proseFindings (rows: GateLeg<Lane> list) : string list = [
    let local = localRows rows
    let reads = gateReads ()

    let rowReadsOf name =
        rowReads
        |> List.tryFind (fst >> (=) name)
        |> Option.map snd
        |> Option.defaultValue []

    for c in proseCovers do
        if not (reads |> List.exists (fun r -> specCovers r c)) then
            sprintf "proseCovers names `%s`, which reads does not cover; the lane covers only what the gate reads" c

        for row in local do
            for r in outsideProse row (rowReadsOf row.Name) do
                if overlaps c r then
                    sprintf
                        "proseCovers names `%s`, but row `%s` reads `%s` and the prose lane does not run that read"
                        c
                        row.Name
                        r

    let named = TestLane.Lists.proseNames |> set
    let declared = proseListReads |> List.map fst |> set

    for n in Set.difference named declared do
        sprintf "TestLane.Lists.proseNames keeps `%s`, which proseListReads does not declare" n

    for n in Set.difference declared named do
        sprintf "proseListReads declares `%s`, which TestLane.Lists.proseNames does not keep" n

    for u, opened in proseListReads do
        let row = rowOfList u

        match local |> List.tryFind (fun r -> r.Name = row) with
        | None -> sprintf "proseListReads names `%s`, whose row `%s` VerifyAll does not run" u row
        | Some r when not (Set.contains Lane.Prose r.Lanes) ->
            sprintf "proseListReads names `%s`, whose row `%s` is not in the prose lane" u row
        | Some _ ->
            for o in opened do
                if not (List.contains o (rowReadsOf row)) then
                    sprintf "proseListReads says `%s` opens `%s`, which rowReads does not declare for `%s`" u o row
]

/// Why the `prose` lane may not stand for a change to `paths`
/// (repository-relative): each path that is a `.NET` default input, or is
/// under a `reads` entry the lane does not cover. A path under a cover is the
/// lane's; a path under nothing the gate reads is gate-inert, and no lane is
/// owed for it. Empty when the lane stands for every path.
let proseRefusals (paths: string list) : string list = [
    let outside =
        gateReads () |> List.filter (fun r -> not (List.contains r proseCovers))

    for p in paths do
        match dotnetDefault |> List.tryFind (fun s -> specCovers s p) with
        | Some s -> sprintf "%s is a .NET default input (%s): the full lane gates it" p s
        | None ->
            match outside |> List.tryFind (fun s -> specCovers s p) with
            | Some s -> sprintf "%s is under `%s`, which rows outside the prose lane read" p s
            | None -> ()
]

let private jsonString (s: string) =
    "\"" + s.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\""

/// Why the record exists, as its `_` member says it.
let private gateReadsNote =
    "GENERATED by `dotnet run --project Build.fsproj -- Gate --render` from GateManifest.fs (stepReads, rowReads, ciOnlyReads, proseCovers, the prose lane's rows and lists, builds) and from gate-exceptions.json (notRead, notBuilt); do not edit by hand. reads: the non-code files the gate verify.ps1 runs reads beyond the .NET default (sources, tests, proofs, build and project files, the formatter configuration, the gate script); a commit touching nothing in the union is gate-inert. Checked by GateReadsCensusTests. ciOnly: the checks only CI runs, which a landing on the local gate (verify.ps1) does not run: one leg per manifest row whose sites name a CI job and not the local gate (a release-only row and a row with no site are not legs, since no CI job runs them), each with the command that runs it locally and the files it reads beyond what every gate compiles (ciOnlyReads; a leg with no declaration reads **, so every landing names it until one is declared). A CI job that arms what the local gate leaves pending on a row the local gate runs (postgres-live, cloud-parity) is not a leg: its row is local. Each notRead entry whose reason says a CI job reads it is covered by some leg's reads. No row sweeps the whole tracked set: the publication-boundary sweep reads docs/**, samples/** and the root README, CONTRIBUTING and SECURITY, so it records those rather than **. builds: what the gate builds (the solution, the driver, and each sample the Samples leg builds); notBuilt: each tracked project it deliberately does not build, with why. Checked by GateReadsCensusTests against every tracked project. lanes: each lane narrower than the full one that can stand for a change, with the env that selects it, the reads entries it covers and the units it runs (<row>/<list> for a list of a Platform-family pack, a bare row name for a row run whole); a change is the lane's when no path is a .NET default input or under a reads entry the lane does not cover. Informational until the landing tooling admits a selected lane under a declared policy; the full lane is the gate. records: each hand-kept record of the gate's held lists, with the legs that read it (the rows whose declared reads name it): a change to the record alone is checked by those legs, and no other leg's verdict can move. landingAnnouncements: false, because this repository's origin is public and takes no landing-announcement refs."

/// Does this repository take landing announcements? A landing tool that
/// announces an in-flight landing does so by publishing a ref on the
/// repository's origin, and that ref names a session of whoever is landing.
/// This repository's origin is public, so it declines them; the record
/// carries the answer because every checkout and integration branch reads it.
let landingAnnouncements = false

/// The record's text over `rows`, as `Gate --render` writes it for the
/// manifest's own rows. Refused while a held-list record does not stand.
let renderGateReadsOf (rows: GateLeg<Lane> list) : string =
    if not recordFindings.IsEmpty then
        failwithf
            "%s is not rendered over a record that does not stand: %s"
            GateReadsFile
            (String.concat "; " recordFindings)

    let paths (ps: string list) =
        ps |> List.map (fun p -> "    " + jsonString p) |> String.concat ",\n"

    let reasoned (entries: (string * string) list) =
        entries
        |> List.map (fun (p, why) -> sprintf "    { \"path\": %s, \"reason\": %s }" (jsonString p) (jsonString why))
        |> String.concat ",\n"

    String.concat "\n" [
        "{"
        sprintf "  \"kind\": %s," (jsonString GateReadsKind)
        sprintf "  \"_\": %s," (jsonString gateReadsNote)
        sprintf "  \"landingAnnouncements\": %b," landingAnnouncements
        "  \"reads\": ["
        paths (gateReads ())
        "  ],"
        "  \"notRead\": ["
        reasoned notRead
        "  ],"
        "  \"ciOnly\": ["
        ciOnly rows
        |> List.map (fun (leg, command, reads) ->
            String.concat "\n" [
                "    {"
                sprintf "      \"leg\": %s," (jsonString leg)
                sprintf "      \"command\": %s," (jsonString command)
                "      \"reads\": ["
                reads |> List.map (fun p -> "        " + jsonString p) |> String.concat ",\n"
                "      ]"
                "    }"
            ])
        |> String.concat ",\n"
        "  ],"
        "  \"lanes\": ["
        "    {"
        sprintf "      \"lane\": %s," (jsonString (TestLane.name Lane.Prose))
        sprintf "      \"env\": %s," (jsonString (TestLane.VariableName + "=" + TestLane.name Lane.Prose))
        "      \"covers\": ["
        proseCovers
        |> List.map (fun p -> "        " + jsonString p)
        |> String.concat ",\n"
        "      ],"
        "      \"units\": ["
        proseUnits rows
        |> List.map (fun u -> "        " + jsonString u)
        |> String.concat ",\n"
        "      ]"
        "    }"
        "  ],"
        "  \"records\": ["
        recordLegs ()
        |> List.map (fun (record, legs) ->
            sprintf
                "    { \"path\": %s, \"legs\": [ %s ] }"
                (jsonString record)
                (legs |> List.map jsonString |> String.concat ", "))
        |> String.concat ",\n"
        "  ],"
        "  \"builds\": ["
        paths builds
        "  ],"
        "  \"notBuilt\": ["
        reasoned notBuilt
        "  ]"
        "}"
        ""
    ]

/// The record's text, exactly as `Gate --render` writes it.
let renderGateReads () : string = renderGateReadsOf (rows unbound)

/// What is wrong with `bodyRows` and `treeWalkers` as declarations over `rows`.
let bodyRowFindings (rows: GateLeg<Lane> list) : string list =
    let bodies, others =
        rows
        |> List.partition (fun r ->
            match r.Kind with
            | LegKind.Body _ -> true
            | LegKind.ExpectoPack _
            | LegKind.Script _ -> false)

    Gate.bodyRowFindings (bodies |> List.map _.Name) bodyRows
    @ [
        for name, _ in treeWalkers do
            if not (others |> List.exists (fun r -> r.Name = name)) then
                sprintf "treeWalkers names `%s`, which is no pack row of the manifest" name
    ]

/// Why the declarations or the committed record disagree with the rows: a
/// key naming no row, a `rowReads` key naming a row the gate does not run,
/// a row declaring file reads without reading the tree, a `ciOnlyReads` key
/// naming no CI-only leg (or twice, or with no reads), and a record that is
/// not the render. Empty when they agree.
let gateReadsFindings (rows: GateLeg<Lane> list) (recordText: string option) : string list = [
    let local = localRows rows |> List.map (fun r -> r.Name, r) |> Map.ofList

    for name, _ in rowReads do
        match rows |> List.exists (fun r -> r.Name = name), Map.tryFind name local with
        | false, _ -> sprintf "rowReads names `%s`, which is no row of the manifest" name
        | true, None ->
            sprintf
                "rowReads names `%s`, which VerifyAll does not run in the full lane; the record describes the gate a landing re-runs (a CI-only leg's reads go in ciOnlyReads)"
                name
        | true, Some row when not (List.contains Input.Tree row.Reads) ->
            sprintf "row `%s` declares file reads in rowReads but its `Reads` does not name the tree" name
        | _ -> ()

    let legs = ciOnlyLegs rows |> List.map _.Name

    for name, reads in ciOnlyReads do
        if not (List.contains name legs) then
            if rows |> List.exists (fun r -> r.Name = name) then
                sprintf
                    "ciOnlyReads names `%s`, which is not a CI-only leg (a row whose sites name a CI job and not the local gate)"
                    name
            else
                sprintf "ciOnlyReads names `%s`, which is no row of the manifest" name

        if List.isEmpty reads || reads |> List.exists String.IsNullOrWhiteSpace then
            sprintf "ciOnlyReads gives `%s` an empty or blank read; a leg's reads are non-empty paths" name

    for name in
        ciOnlyReads
        |> List.map fst
        |> List.countBy id
        |> List.filter (snd >> (<) 1)
        |> List.map fst do
        sprintf "ciOnlyReads declares `%s` more than once" name

    yield! proseFindings rows

    for record, legs in recordLegs () do
        if List.isEmpty legs then
            sprintf "the record %s is read by no row's rowReads, so a change to it would name no leg" record

    yield! recordFindings

    match recordText with
    | None -> sprintf "%s is absent; `Gate --render` writes it" GateReadsFile
    | Some _ when not recordFindings.IsEmpty -> ()
    | Some text when text.Replace("\r\n", "\n") <> renderGateReads () ->
        sprintf
            "%s is not the render of GateManifest.fs (stepReads, rowReads, ciOnlyReads, builds) and %s (notRead, notBuilt)"
            GateReadsFile
            GateExceptions.FileName
    | Some _ -> ()
]

// ─── The timings record: gate-timings.json ───────────────────────────
//
// `gate-timings.json` at the repository root is the committed fold of the
// gate's admission journal (`VerifyGate.Runs`), one SECTION per machine,
// keyed by the machine's hashed label. Each machine's journal lives in its
// own clone, and a median over two journals is the median of neither, so a
// fold writes only the folding machine's section and every other section
// stays as it was parsed, byte for byte. A section holds its window, per
// lane the median and p90 wall clock of the green `VerifyAll` runs beside
// the median and p90 of their bodies, and per row the median seconds over
// the green full-lane runs. The top-level members copy one section, the
// primary, so a reader that knows nothing of sections still reads one
// machine's full-lane figure. `dotnet run -- GateTimings --record` writes
// it; nothing else does. The planning tooling that reads a repository's
// `gate-timings.json` prices the gate from it, and `VerifyGate`'s
// stale-holder bound and gated set read the row budgets of the section a
// machine chooses (`chooseSection`, `withRecordedBudgets`).
//
// It is gate-inert (listed in `notRead`): `GateReconcile` reads it only
// to hold it against the manifest, and `--record` refuses to write a
// record that check would fail, so committing a fold never flips a
// verdict.

/// The record's file name, at the repository root.
let GateTimingsFile = "gate-timings.json"

/// The `kind` the record carries.
let GateTimingsKind = "gateTimings"

/// How old the chosen section's window may grow before `GateReconcile` warns.
let TimingsStaleAfter = TimeSpan.FromDays 14.

/// How long before the newest section's window ended another section's may
/// have ended and still be kept: `--record` drops an older one. Measured
/// against the newest `until` in the record, never the clock, so a fold
/// writes the same record whenever and in whatever order it runs.
let SectionAgeOut = TimeSpan.FromDays 60.

/// The label a machine carries in the committed record: the first eight
/// hex digits of the SHA-256 of its upper-cased host name. Stable per
/// machine and says nothing about it. The journal is machine-local and
/// keeps the host name; the record, which is published, never does.
let machineLabel (host: string) =
    let digest =
        Security.Cryptography.SHA256.HashData(Text.Encoding.UTF8.GetBytes(host.Trim().ToUpperInvariant()))

    Convert.ToHexString(digest, 0, 4).ToLowerInvariant()

/// A lane's body figures: seconds of `elapsedSeconds`, the run under the
/// gate, which is what the lane's rows sum to, over `Runs` green runs.
type BodyTiming = { Median: float; P90: float; Runs: int }

/// A lane's figures: seconds, over the green `VerifyAll` runs in that lane.
/// With `Body`, `Median` and `P90` are the wall clock (`wallSeconds`, what
/// a landing waits), folded over the `Runs` runs whose journal line records
/// one, and `Body` is the body over every green run. Without `Body` no run
/// in the lane recorded a wall clock, and `Median` and `P90` are the body
/// over the `Runs` green runs: a wall figure is never written alone.
type LaneTiming = {
    Median: float
    P90: float
    Runs: int
    Body: BodyTiming option
}

/// A row's figures: seconds, over the green full-lane runs that ran it.
type RowTiming = { Median: float; Runs: int }

/// One machine's fold.
type TimingsSection = {
    /// The window's start: `Until` less the fold's width.
    Since: DateTimeOffset
    /// When the newest run the machine's journal holds ended (its `endedAt`).
    Until: DateTimeOffset
    /// Every run of this machine in the window, green or not, of every gated target.
    Runs: int
    /// Sorted by lane name.
    Lanes: (string * LaneTiming) list
    /// Sorted by row name.
    Rows: (string * RowTiming) list
    /// The commit this section was folded at. Not part of what a re-fold
    /// compares: a fold that differs only here leaves the file alone.
    FoldedAt: string option
}

/// The record, as `GateTimings --record` writes it: one section per
/// machine label, sorted ordinally by label.
type Timings = {
    Sections: (string * TimingsSection) list
}

let private invariant = Globalization.CultureInfo.InvariantCulture

/// Seconds as the record writes them: one decimal, invariant.
let private secondsText (s: float) = s.ToString("0.0", invariant)

let private stampText (t: DateTimeOffset) =
    t.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ", invariant)

let private ordinal (a: string, _) (b: string, _) = String.CompareOrdinal(a, b)

/// The green full-lane runs a section folds: the body's count where the
/// lane carries one, since the body folds every green run.
let private greenFullRuns (s: TimingsSection) =
    match s.Lanes |> List.tryFind (fun (name, _) -> name = "full") with
    | Some(_, lane) -> lane.Body |> Option.map _.Runs |> Option.defaultValue lane.Runs
    | None -> 0

/// The primary section, whose figures the top-level members copy: the one
/// with the most green full-lane runs, then the newest `until`, then the
/// ordinally first label. Order-free: it reads the sections, not the
/// order they were folded in.
let primarySection (t: Timings) : (string * TimingsSection) option =
    t.Sections
    |> List.sortWith (fun (la, a) (lb, b) ->
        match compare (greenFullRuns b) (greenFullRuns a) with
        | 0 ->
            match compare b.Until a.Until with
            | 0 -> String.CompareOrdinal(la, lb)
            | c -> c
        | c -> c)
    |> List.tryHead

/// Why the record exists, as its `_` member says it.
let private gateTimingsNote =
    "GENERATED by `dotnet run --project Build.fsproj -- GateTimings --record` from the gate's admission journal (<common git dir>/fuaran-gate/verify-runs.jsonl); do not edit by hand. Seconds. sections: one per machine, keyed by its hashed label (the first 8 hex digits of the SHA-256 of the upper-cased host name, never a host name); a --record folds only the folding machine's runs and rewrites only its section, keeping every other as it was, and drops a section whose until is more than 60 days before the newest section's. machines lists the sections' labels. primary names the section the top-level since, until, runs, foldedAt, lanes and rows copy: the one with the most green full-lane runs, then the newest until, then the ordinally first label. A reader on a machine reads its own section, else the primary. In a section: lanes per lane over its green VerifyAll runs; median and p90 are the wall clock, wallSeconds from startedAt to endedAt: the admission wait and every leg, from the launcher's stamp when it set TOOLUP_VERIFY_STARTED_AT (then restore, format check and solution build too), else from the VerifyAll process's start; a planner reads these, since a landing waits that long. They fold only the runs whose journal line records a wall clock, and runs counts those; body holds the median and p90 of elapsedSeconds, the run under the gate, over every green run, which is what the rows sum to, and its runs counts those. A lane without body has no run recording a wall clock: its median and p90 are the body, and runs counts its green runs. rows: median of each row over the green full-lane runs, which is the Budget the gate's stale-holder bound sums. The window is the given width ending at the machine's newest recorded run; foldedAt is the commit that section was folded at. A re-fold that changes nothing but foldedAt leaves the file as it is. Gate-inert: listed in gate-reads.json's notRead."

/// An object member at `indent` holding `entries`, one per line.
let private objectMember (indent: string) (name: string) (entries: string list) (last: bool) = [
    let comma = if last then "" else ","

    match entries with
    | [] -> sprintf "%s%s: {}%s" indent (jsonString name) comma
    | entries ->
        sprintf "%s%s: {" indent (jsonString name)
        String.concat ",\n" entries
        sprintf "%s}%s" indent comma
]

/// A section's members at `indent`, in a fixed order: the window, the
/// runs, the folding commit, the lanes and the rows, each sorted ordinally.
let private sectionMembers (indent: string) (last: bool) (s: TimingsSection) : string list = [
    let inner = indent + "  "

    let lanes =
        s.Lanes
        |> List.sortWith ordinal
        |> List.map (fun (name, l) ->
            let body =
                match l.Body with
                | Some b ->
                    sprintf
                        ", \"body\": { \"median\": %s, \"p90\": %s, \"runs\": %d }"
                        (secondsText b.Median)
                        (secondsText b.P90)
                        b.Runs
                | None -> ""

            sprintf
                "%s%s: { \"median\": %s, \"p90\": %s, \"runs\": %d%s }"
                inner
                (jsonString name)
                (secondsText l.Median)
                (secondsText l.P90)
                l.Runs
                body)

    let rows =
        s.Rows
        |> List.sortWith ordinal
        |> List.map (fun (name, r) ->
            sprintf "%s%s: { \"median\": %s, \"runs\": %d }" inner (jsonString name) (secondsText r.Median) r.Runs)

    sprintf "%s\"since\": %s," indent (jsonString (stampText s.Since))
    sprintf "%s\"until\": %s," indent (jsonString (stampText s.Until))
    sprintf "%s\"runs\": %d," indent s.Runs

    match s.FoldedAt with
    | Some commit -> sprintf "%s\"foldedAt\": %s," indent (jsonString commit)
    | None -> ()

    yield! objectMember indent "lanes" lanes false
    yield! objectMember indent "rows" rows last
]

/// The record's text, exactly as `GateTimings --record` writes it: keys in
/// a fixed order, the primary's copy at the top, then every section by
/// label, lanes and rows sorted ordinally, seconds to one decimal.
let renderTimings (t: Timings) : string =
    let sections = t.Sections |> List.sortWith ordinal

    let sectionBlocks =
        sections
        |> List.mapi (fun i (label, s) ->
            String.concat "\n" [
                sprintf "    %s: {" (jsonString label)
                yield! sectionMembers "      " true s
                if i = sections.Length - 1 then "    }" else "    },"
            ])

    String.concat "\n" [
        "{"
        sprintf "  \"kind\": %s," (jsonString GateTimingsKind)
        sprintf "  \"_\": %s," (jsonString gateTimingsNote)

        match primarySection t with
        | Some(label, s) ->
            sprintf "  \"primary\": %s," (jsonString label)
            sprintf "  \"machines\": [%s]," (sections |> List.map (fst >> jsonString) |> String.concat ", ")
            yield! sectionMembers "  " false s
        | None -> "  \"machines\": [],"

        match sectionBlocks with
        | [] -> "  \"sections\": {}"
        | blocks ->
            "  \"sections\": {"
            yield! blocks
            "  }"
        "}"
        ""
    ]

/// Rows that were renamed, old name to current name. The admission journal
/// and a committed record keep the name a row ran under, so a measurement
/// taken before a rename is read under the row's current name: the record's
/// sections when they are parsed, and the journal's legs when they are
/// folded. An entry can go once no fold window or committed section holds
/// the old name.
let renamedRows: (string * string) list = [
    "Build", "Platform.Build"
    "Classification", "Platform.Classification"
    "DataSubject", "Platform.DataSubject"
    "ReportingDocx", "Reporting.Docx"
    "ReportingXlsx", "Reporting.Xlsx"
    "ReportingHtmlPdf", "Reporting.HtmlPdf"
    "OpenXmlSpreadsheet", "OpenXml.Spreadsheet"
    "SvgRasterizerSkia", "OpenXml.SvgRasterizer.Skia"
    "CompanionsIsolation", "Companions.Isolation"
    "CloudParity", "Cloud.Parity"
    "RemotingAnalyzers", "Remoting.Analyzers"
    "AIEvaluation", "AI.Evaluation"
    "WireTests", "AI.Wire"
    "WireConformance", "AI.Wire.Conformance"
    "FuaranCoResolution", "FuaranOneVersionPerFamily"
    "FuaranCoBuild", "FuaranPublishedConsumerBuild"
    "FuaranReferences", "FuaranRuntimeBinding"
    "UploadResults", "BlobResultsChecked"
    "NavRoleFinding", "DeprecatedNavGroupFallback"
    "Fable", "ClientTier"
    "WireFable", "AI.Wire.Fable"
    "WireConformanceFable", "AI.Wire.Conformance.Fable"
]

/// A row's current name: `name` itself unless `renamedRows` renamed it.
let currentRowName (name: string) =
    renamedRows
    |> List.tryFind (fst >> (=) name)
    |> Option.map snd
    |> Option.defaultValue name

/// One section's members read from `e`. A lane's `body` written before it
/// carried its own `runs` folded every green run the lane counted, so it
/// reads the lane's count. A row is read under its current name
/// (`currentRowName`); where the section holds a row under both its old and
/// its current name, the current name's figure is kept.
let private parseSection (e: Text.Json.JsonElement) : TimingsSection =
    let prop (name: string) =
        match e.TryGetProperty name with
        | true, v -> v
        | _ -> failwithf "it has no `%s`" name

    let stamp (name: string) =
        DateTimeOffset.Parse((prop name).GetString(), invariant, Globalization.DateTimeStyles.AssumeUniversal)

    let entries (name: string) = [
        for p in (prop name).EnumerateObject() do
            p.Name, p.Value
    ]

    {
        Since = stamp "since"
        Until = stamp "until"
        Runs = (prop "runs").GetInt32()
        Lanes = [
            for name, v in entries "lanes" ->
                let runs = v.GetProperty("runs").GetInt32()

                name,
                {
                    LaneTiming.Median = v.GetProperty("median").GetDouble()
                    P90 = v.GetProperty("p90").GetDouble()
                    Runs = runs
                    Body =
                        match v.TryGetProperty "body" with
                        | true, b ->
                            Some {
                                BodyTiming.Median = b.GetProperty("median").GetDouble()
                                P90 = b.GetProperty("p90").GetDouble()
                                Runs =
                                    match b.TryGetProperty "runs" with
                                    | true, n -> n.GetInt32()
                                    | _ -> runs
                            }
                        | _ -> None
                }
        ]
        Rows =
            [
                for name, v in entries "rows" ->
                    name,
                    {
                        RowTiming.Median = v.GetProperty("median").GetDouble()
                        Runs = v.GetProperty("runs").GetInt32()
                    }
            ]
            |> List.sortBy (fun (name, _) -> currentRowName name <> name)
            |> List.map (fun (name, timing) -> currentRowName name, timing)
            |> List.distinctBy fst
        FoldedAt =
            match e.TryGetProperty "foldedAt" with
            | true, v -> Some(v.GetString())
            | _ -> None
    }

/// Read a record. `Error` names why the text is not one. The sections are
/// the record; the top-level copy of the primary is not read back. A record
/// written before sections reads as one section keyed by its sole
/// `machines` label; one whose `machines` names several labels, or none,
/// folded runs no one section can hold, and is not a record.
let parseTimings (text: string) : Result<Timings, string> =
    try
        use doc = Text.Json.JsonDocument.Parse text
        let r = doc.RootElement

        match r.TryGetProperty "kind" with
        | true, kind when kind.GetString() <> GateTimingsKind ->
            Error(sprintf "its kind is `%s`, not `%s`" (kind.GetString()) GateTimingsKind)
        | false, _ -> Error "it has no `kind`"
        | _ ->
            match r.TryGetProperty "sections" with
            | true, sections ->
                Ok {
                    Sections =
                        [
                            for p in sections.EnumerateObject() do
                                p.Name, parseSection p.Value
                        ]
                        |> List.sortWith ordinal
                }
            | _ ->
                let machines =
                    match r.TryGetProperty "machines" with
                    | true, m -> [ for label in m.EnumerateArray() -> label.GetString() ]
                    | _ -> []

                match machines with
                | [ label ] -> Ok { Sections = [ label, parseSection r ] }
                | labels ->
                    Error(
                        sprintf
                            "it predates per-machine sections and its window folds %d machines' runs together, which no one section can hold; re-run `GateTimings --record`"
                            labels.Length
                    )
    with e ->
        Error e.Message

/// `t` with `label`'s section set to `section`, then every section whose
/// window ended more than `SectionAgeOut` before the newest section's
/// dropped. Returns the record and the dropped sections' labels with the
/// instant each window ended. The newest section is never dropped.
let mergeSection (label: string) (section: TimingsSection) (t: Timings) : Timings * (string * DateTimeOffset) list =
    let merged =
        (label, section) :: (t.Sections |> List.filter (fun (l, _) -> l <> label))

    let newest = merged |> List.map (fun (_, s) -> s.Until) |> List.max

    let kept, dropped =
        merged |> List.partition (fun (_, s) -> newest - s.Until <= SectionAgeOut)

    {
        Sections = kept |> List.sortWith ordinal
    },
    dropped |> List.sortWith ordinal |> List.map (fun (l, s) -> l, s.Until)

/// What `GateTimings --record` writes, and what it says about it.
type RecordFold = {
    /// The record after the fold.
    Record: Timings
    /// Its text.
    Text: string
    /// The existing text already holds this fold: nothing to write.
    Unchanged: bool
    /// The sections the age-out dropped, with the instant each window ended.
    Dropped: (string * DateTimeOffset) list
    /// Why the existing text could not be read as a record, when it could
    /// not: nothing in it is kept.
    Discarded: string option
}

/// The fold of `label`'s `section` into the `existing` record text (absent
/// when there is none), stamping `commit` as the section's `foldedAt`. When
/// the existing text, with the section's own `foldedAt`, is already what the
/// merge renders, it is `Unchanged`: the comparison is of text, not figures,
/// so a change to how the record is written rewrites it.
let recordFold
    (existing: string option)
    (label: string)
    (section: TimingsSection)
    (commit: string option)
    : RecordFold =
    let prior, discarded =
        match existing |> Option.map parseTimings with
        | None -> { Sections = [] }, None
        | Some(Ok t) -> t, None
        | Some(Error why) -> { Sections = [] }, Some why

    let keptCommit =
        prior.Sections
        |> List.tryFind (fun (l, _) -> l = label)
        |> Option.bind (fun (_, s) -> s.FoldedAt)

    // A section dropped here when the text is unchanged can only be the
    // folding machine's own: any other would have changed the text.
    let asBefore, droppedAsBefore =
        mergeSection label { section with FoldedAt = keptCommit } prior

    let before = renderTimings asBefore

    if existing |> Option.map (fun text -> text.Replace("\r\n", "\n")) = Some before then
        {
            Record = asBefore
            Text = before
            Unchanged = true
            Dropped = droppedAsBefore
            Discarded = None
        }
    else
        let record, dropped = mergeSection label { section with FoldedAt = commit } prior

        {
            Record = record
            Text = renderTimings record
            Unchanged = false
            Dropped = dropped
            Discarded = discarded
        }

/// Read the record at the repository root `root`; `None` when it is absent
/// or does not parse (`timingsFindings` names which).
let readTimings (root: string) : Timings option =
    let path = IO.Path.Combine(root, GateTimingsFile)

    if IO.File.Exists path then
        parseTimings (IO.File.ReadAllText path) |> Result.toOption
    else
        None

/// The section a reader chose, and whether it is the reader's machine's.
type ChosenSection = {
    Label: string
    Section: TimingsSection
    /// The reader's own machine's section; otherwise the primary.
    Own: bool
}

/// The section a reader on the machine labelled `label` reads: its own
/// when the record carries one, else the primary (a CI runner, a machine
/// that never folded).
let chooseSection (label: string) (t: Timings) : ChosenSection option =
    match t.Sections |> List.tryFind (fun (l, _) -> l = label) with
    | Some(l, s) -> Some { Label = l; Section = s; Own = true }
    | None ->
        primarySection t
        |> Option.map (fun (l, s) -> { Label = l; Section = s; Own = false })

/// The section a finding names, and why it was the one read.
let describeSection (chosen: ChosenSection) =
    if chosen.Own then
        sprintf "section %s, this machine's" chosen.Label
    else
        sprintf "section %s, the primary; this machine has none" chosen.Label

/// The section the machine labelled `label` reads from the record at the
/// repository root `root`, if there is one.
let recordedSection (label: string) (root: string) : TimingsSection option =
    readTimings root |> Option.bind (chooseSection label) |> Option.map _.Section

/// Where a row's budget comes from.
[<RequireQualifiedAccess>]
type BudgetSource =
    /// The section's median for the row, over `runs` runs.
    | Measured of median: TimeSpan * runs: int
    /// The row's declared seed: the section carries no median for it.
    | Seed of TimeSpan
    /// Neither.
    | Unbudgeted

/// Where `row`'s budget comes from, given the chosen section.
let budgetSource (section: TimingsSection option) (row: GateLeg<Lane>) : BudgetSource =
    match
        section
        |> Option.bind (fun s -> s.Rows |> List.tryFind (fun (name, _) -> name = row.Name))
    with
    | Some(_, measured) -> BudgetSource.Measured(TimeSpan.FromSeconds measured.Median, measured.Runs)
    | None ->
        match row.Budget with
        | Some s -> BudgetSource.Seed s
        | None -> BudgetSource.Unbudgeted

/// The rows with every budget the chosen section measures read from it; a
/// row the section does not measure keeps its seed.
let withRecordedBudgets (section: TimingsSection option) (rows: GateLeg<Lane> list) : GateLeg<Lane> list =
    rows
    |> List.map (fun row ->
        match budgetSource section row with
        | BudgetSource.Measured(median, _) -> { row with Budget = Some median }
        | BudgetSource.Seed _
        | BudgetSource.Unbudgeted -> row)

/// The record held against the rows by the machine labelled `label`, at
/// `now`, over the section that machine reads (`chooseSection`), which
/// every finding names. Red (`GateReconcile` fails): absent, unreadable,
/// holding no section, a row the chosen section measures that `VerifyAll`
/// does not run in the full lane, a row it runs that the chosen section
/// does not measure and that declares no seed. Warnings: the chosen
/// section's window ended more than `TimingsStaleAfter` ago, and another
/// section measures a row `VerifyAll` no longer runs, which only a fold on
/// that section's machine refreshes, so it never refuses this machine.
let timingsFindings
    (rows: GateLeg<Lane> list)
    (label: string)
    (now: DateTimeOffset)
    (recordText: string option)
    : string list * string list =
    match recordText with
    | None -> [ sprintf "%s is absent; `GateTimings --record` writes it" GateTimingsFile ], []
    | Some text ->
        match parseTimings text with
        | Error why -> [ sprintf "%s is not a timings record: %s" GateTimingsFile why ], []
        | Ok t ->
            match chooseSection label t with
            | None ->
                [
                    sprintf "%s holds no section; `GateTimings --record` writes one" GateTimingsFile
                ],
                []
            | Some chosen ->
                let local = localRows rows

                let runs name =
                    local |> List.exists (fun r -> r.Name = name)

                let named = describeSection chosen
                let measured = chosen.Section.Rows |> List.map fst |> Set.ofList

                let errors = [
                    for name in measured do
                        if not (runs name) then
                            sprintf
                                "%s (%s) measures `%s`, which is no row VerifyAll runs in the full lane; re-run `GateTimings --record`"
                                GateTimingsFile
                                named
                                name

                    for row in local do
                        if not (Set.contains row.Name measured) && row.Budget.IsNone then
                            sprintf
                                "row `%s` has no median in %s (%s) and declares no seed; re-run `GateTimings --record` over a window it ran in, or give it a seed"
                                row.Name
                                GateTimingsFile
                                named
                ]

                let warnings = [
                    if now - chosen.Section.Until > TimingsStaleAfter then
                        sprintf
                            "%s (%s): its window ended %s, more than %d days ago; run `GateTimings --record` and commit it"
                            GateTimingsFile
                            named
                            (stampText chosen.Section.Until)
                            (int TimingsStaleAfter.TotalDays)

                    for other, section in t.Sections do
                        if other <> chosen.Label then
                            for name, _ in section.Rows do
                                if not (runs name) then
                                    sprintf
                                        "%s (section %s, another machine's) measures `%s`, which is no row VerifyAll runs in the full lane; only a `GateTimings --record` on that machine refreshes it"
                                        GateTimingsFile
                                        other
                                        name
                ]

                errors, warnings