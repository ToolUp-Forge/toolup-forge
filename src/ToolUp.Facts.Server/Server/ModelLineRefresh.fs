// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

namespace ToolUp.Facts

open System
open Microsoft.Extensions.DependencyInjection
open ToolUp.Platform
open ToolUp.Platform.Infra
open ToolUp.Platform.Jobs

// ─── A model line refreshed by declared rules ─────────────────────────
//
// A model fitted once goes stale as facts arrive. A REFRESH POLICY declares,
// per model line, how the line keeps up: which fact-slice vintages trigger a
// refit, the spec refitted, the window it reads, how often it may refit, the
// bands inside which the refit is promoted without a person, and how old the
// line's data may grow. The loop, per new vintage:
//
//   1. **Trigger.** A vintage the slice job MINTED. An unchanged slice mints
//      nothing, so it triggers nothing; and a vintage the line has already
//      been refreshed on is answered from its stored record.
//   2. **Quality battery.** Generic checks over the vintage's rows, each named
//      and each structural or advisory. A structural defect refuses the
//      vintage: nothing is fitted on it.
//   3. **Refit.** The declared spec on the vintage, through the fit envelope,
//      charged to the compute budget where one is composed. Expanding reads
//      the whole vintage; sliding reads only its most recent periods.
//   4. **Shadow and compare.** The candidate beside the line's current
//      artifact on the periods the current artifact never saw, through the
//      evaluation harness, with the stability report between them.
//   5. **Promote or queue.** The declared bands are tolerances of a promotion
//      policy bound to the line. Inside them the candidate is promoted onto
//      the line by the rule, recorded with the rule and the person who
//      declared it; outside, it is queued and nothing a reader sees moves. A
//      policy that declares no band promotes nothing, and a candidate of
//      another spec than the line's current artifact is always a person's.
//
// Rollback is a promotion onto the line of the earlier artifact, which a
// promotion never retires.
//
// Six portability rules (GP 12): identity by value (line names, dataset
// versions, composite keys); async at every boundary; the policy and every
// outcome are data, and every refusal is typed; stateless between calls,
// with every read from the stores; ordering only within one line; the
// instants are the caller's clock, recorded.

/// How a refit reads its vintage.
[<RequireQualifiedAccess>]
type RefreshWindow =
    /// Every period the vintage holds (the default): a refit on a vintage is
    /// a fresh fit on it.
    | Expanding
    /// Only the vintage's most recent `periods` distinct periods, refitted
    /// from scratch.
    | Sliding of periods: int

/// How often a line may refit.
[<RequireQualifiedAccess>]
type RefitCadence =
    /// On every new vintage (the default).
    | EveryVintage
    /// At most once in `interval`: a vintage arriving sooner after the last
    /// refit is deferred, and the next trigger takes it.
    | AtMostEvery of interval: TimeSpan

/// The fit a refresh runs on each new vintage. Its spec is the line's: a
/// candidate of any other spec is promoted only by a person.
type RefitSpec = {
    /// The registered fit provider's `Kind`.
    ProviderKind: string
    Spec: ModelSpecRef
    Seed: int64
    /// The gates every refit is held to. A candidate failing one is not compared.
    Gates: GateSpec list
}

/// The generic per-vintage checks' parameters.
type VintageQualityOptions = {
    /// The factor by which a subject's latest value may differ from the
    /// median of its earlier values before `scale-shift` reports it.
    ScaleShiftFactor: float
}

/// A refresh policy: how one model line keeps up with its facts. Versioned
/// like any other declared configuration.
type ModelLineRefreshPolicy = {
    /// The line refreshed.
    Line: string
    /// Recorded as the author of every promotion the policy makes.
    PolicyId: string
    /// The operator's version of the declared rules.
    Version: int
    /// The person who declared the rules, recorded on every promotion. A
    /// policy naming nobody promotes nothing.
    DeclaredBy: string option
    /// The fact-slice binding whose minted vintages trigger a refit.
    DatasetId: string
    Refit: RefitSpec
    Window: RefreshWindow
    Cadence: RefitCadence
    /// The bands: every tolerance must hold for the candidate to be promoted
    /// by the rule. Read against the shadow comparison: the candidate's
    /// holdout metrics and `diagnostic.<name>`, judged against the current
    /// artifact's, and the stability report as `stability.*`. **Empty
    /// promotes nothing.**
    PromoteWhen: PromotionTolerance list
    /// A floor: a candidate proven to breach one is rejected.
    RejectUnless: PromotionTolerance list
    /// What the rule may do. `ModelTransitionAuthority.none` (the default)
    /// judges and records, and moves nothing; promotion needs `Approved`
    /// (`ModelLineRefreshPolicy.promotionGrant`).
    Grant: ModelTransitionAuthority
    /// How old the line's data may grow before the line is stated stale.
    StalenessLimit: TimeSpan option
    Quality: VintageQualityOptions
}

/// Whether a failed check refuses the vintage.
[<RequireQualifiedAccess>]
type VintageQualityKind =
    /// A failure refuses the vintage: nothing is fitted on it.
    | Structural
    /// A failure is reported and refuses nothing.
    | Advisory

/// One named check of the battery, as it came out on one vintage.
type VintageQualityCheck = {
    Name: string
    Kind: VintageQualityKind
    Passed: bool
    /// What the check found, at most `VintageQuality.MaxFindings` lines.
    Findings: string list
}

/// What one refresh came to.
[<RequireQualifiedAccess>]
type ModelLineRefreshOutcome =
    /// The bound dataset has no vintage yet.
    | NoVintage
    /// The line has no current artifact: its first promotion is a person's.
    | NoIncumbent
    /// The line's current artifact was fitted on this vintage.
    | UpToDate
    /// The cadence does not admit a refit yet.
    | Deferred
    /// A structural check failed; nothing was fitted.
    | VintageRefused
    /// The compute budget refused the refit.
    | BudgetDenied
    /// The fit envelope or the registry failed the refit. A later pass on the
    /// same vintage refits again.
    | FitFailed
    /// The fit provider refused the refit terminally
    /// (`ModelProviderRefusedException`); `Detail` carries the provider's
    /// reason. The same request would be refused again, so the line is not
    /// refit until a new vintage arrives or the policy's version moves. The
    /// provider's own version is not part of that key: a provider upgrade
    /// that would lift the refusal needs a new policy version.
    | FitRefused
    /// The refit failed a declared gate; it was registered and not compared.
    | GateFailed
    /// Promoted onto the line by the rule.
    | Promoted
    /// Held for a person; the line is unchanged.
    | Queued
    /// A declared floor was breached; the candidate was retired.
    | Rejected

[<RequireQualifiedAccess>]
module ModelLineRefreshOutcome =

    /// An outcome a replay of the same vintage answers from the record: the
    /// same vintage under the same rules would come to it again.
    let isFinal (outcome: ModelLineRefreshOutcome) : bool =
        match outcome with
        | ModelLineRefreshOutcome.UpToDate
        | ModelLineRefreshOutcome.VintageRefused
        | ModelLineRefreshOutcome.FitRefused
        | ModelLineRefreshOutcome.GateFailed
        | ModelLineRefreshOutcome.Promoted
        | ModelLineRefreshOutcome.Queued
        | ModelLineRefreshOutcome.Rejected -> true
        | ModelLineRefreshOutcome.NoVintage
        | ModelLineRefreshOutcome.NoIncumbent
        | ModelLineRefreshOutcome.Deferred
        | ModelLineRefreshOutcome.BudgetDenied
        | ModelLineRefreshOutcome.FitFailed -> false

/// The stored record of one refresh of one line on one vintage.
type ModelLineRefreshRecord = {
    /// Deterministic over `(scope, line, policy version, vintage)`.
    RecordId: string
    ScopeId: string
    Line: string
    PolicyId: string
    PolicyVersion: int
    /// The vintage the refresh ran on; `None` when the dataset had none.
    Vintage: DatasetVersionRef option
    /// The vintage's fact-slice address, where it carries one.
    VintageAddress: string
    /// The battery's checks on the vintage, in battery order.
    Quality: VintageQualityCheck list
    /// What the refit read: the vintage, or its sliding window.
    Input: DatasetVersionRef option
    /// The line's current artifact when the refresh ran.
    IncumbentKeyHash: string option
    CandidateKeyHash: string option
    /// The periods the current artifact never saw, which both were evaluated on.
    Holdout: DatasetVersionRef option
    ComparisonId: string option
    Outcome: ModelLineRefreshOutcome
    /// Why, in one line.
    Detail: string
    RecordedAt: DateTimeOffset
}

/// Why a refresh could not run at all. Every judgment is a recorded outcome;
/// these are the cases with nothing to record.
[<RequireQualifiedAccess>]
type ModelLineRefreshError =
    /// The policy is malformed (`ModelLineRefreshPolicy.malformed`).
    | Malformed of reason: string
    /// A store the refresh reads or writes could not answer.
    | StoreFailure of reason: string
    /// The promotion policy could not record its decision.
    | PromotionFailure of PromotionPolicyError

[<RequireQualifiedAccess>]
module ModelLineRefreshError =
    let describe (error: ModelLineRefreshError) : string =
        match error with
        | ModelLineRefreshError.Malformed reason -> "malformed refresh policy: " + reason
        | ModelLineRefreshError.StoreFailure reason -> "model line refresh storage failure: " + reason
        | ModelLineRefreshError.PromotionFailure e -> PromotionPolicyError.describe e

/// What a line's freshness is: the artifact it names and how old its data are.
type ModelLineFreshness = {
    Line: string
    /// The line's current artifact; `None` when it names none.
    Current: string option
    /// The vintage the current artifact's fit read.
    TrainedOn: DatasetVersionRef option
    /// When that vintage's facts were read (`factSlice.readAt`), or when it
    /// was written where it carries no read instant.
    DataAsOf: DateTimeOffset option
    /// Past the policy's staleness limit, or naming no artifact at all.
    Stale: bool
}

/// The substrate a refresh runs over.
type ModelLineRefreshDeps = {
    /// The registry beneath any registration observer: the refresh judges
    /// each candidate itself, after its shadow comparison.
    Registry: IModelRegistry
    Lines: IModelLineStore
    Fits: ModelFitProviderRegistry
    /// The evaluation harness. Its scorer must score a `Fitted` candidate
    /// (`ModelScorePolicy.permissive`); one that refuses leaves no shadow
    /// comparison, and the candidate is queued.
    Evaluations: IModelEvaluationRunner
    Datasets: IDatasetStore
    /// Where refresh records, shadow comparisons and promotion decisions live.
    DataObjects: IDataObjectStore
    Audit: IAuditLog
    /// The compute budget a refit is charged to; `None` charges nothing.
    Budget: ComputeBudgetGuard option
    Now: unit -> DateTimeOffset
}

/// The refresh policies a composition root declares
/// (`FactsComposeOptions.ModelLineRefresh`), and how their substrate is
/// built from the container.
type ModelLineRefreshDeclaration = {
    Policies: ModelLineRefreshPolicy list
    Deps: IServiceProvider -> ModelLineRefreshDeps
}

[<RequireQualifiedAccess>]
module VintageQuality =

    /// The most findings one check records.
    [<Literal>]
    let MaxFindings = 20

    /// The name of a period's end column, where a vintage carries one (a
    /// fact-slice vintage's).
    [<Literal>]
    let PeriodEndColumn = "period_to"

    /// The defaults: a scale shift is a factor of ten.
    let defaults: VintageQualityOptions = { ScaleShiftFactor = 10.0 }

    type private Observation = {
        Subject: string
        From: DateTimeOffset
        To: DateTimeOffset option
        Value: float option
    }

    let private instant (t: DateTimeOffset) = t.UtcDateTime.ToString("o")

    let private timestamp (value: DatasetValue) : DateTimeOffset option =
        match value with
        | DatasetValue.Timestamp t -> Some t
        | _ -> None

    /// The column positions the battery reads: the period start (the
    /// `PanelPeriod` timestamp), the target, the subject (`PanelUnit`, where
    /// declared) and the period end (`PeriodEndColumn`, where carried).
    let private shapeOf (schema: DatasetSchema) =
        let index pick =
            schema.Columns |> List.tryFindIndex pick

        let starts =
            index (fun c -> c.Role = DatasetColumnRole.PanelPeriod && c.DType = DatasetDType.Timestamp)

        let targets =
            schema.Columns |> List.filter (fun c -> c.Role = DatasetColumnRole.Target)

        match starts, targets with
        | None, _ -> Error "the vintage declares no timestamp period column"
        | _, [ _ ] ->
            Ok(
                starts.Value,
                index (fun c -> c.Role = DatasetColumnRole.Target) |> Option.get,
                index (fun c -> c.Role = DatasetColumnRole.PanelUnit),
                index (fun c -> c.Name = PeriodEndColumn && c.DType = DatasetDType.Timestamp)
            )
        | _, targets -> Error(sprintf "the vintage declares %d target columns; one is checked" (List.length targets))

    let private check (name: string) (kind: VintageQualityKind) (findings: string list) : VintageQualityCheck = {
        Name = name
        Kind = kind
        Passed = List.isEmpty findings
        Findings = List.truncate MaxFindings findings
    }

    let private median (xs: float list) =
        match List.sort xs with
        | [] -> None
        | sorted ->
            let n = List.length sorted

            if n % 2 = 1 then
                Some(List.item (n / 2) sorted)
            else
                Some((List.item (n / 2 - 1) sorted + List.item (n / 2) sorted) / 2.0)

    /// Run the battery over a vintage's rows. Every check runs and is
    /// reported; `refuses` says whether the result refuses the vintage.
    let run
        (options: VintageQualityOptions)
        (schema: DatasetSchema)
        (rows: DatasetRow list)
        : VintageQualityCheck list =
        match shapeOf schema with
        | Error reason -> [ check "shape" VintageQualityKind.Structural [ reason ] ]
        | Ok(fromAt, valueAt, subjectAt, toAt) ->
            let observations =
                rows
                |> List.choose (fun row ->
                    let cell i = List.item i row.Cells

                    timestamp (cell fromAt)
                    |> Option.map (fun from -> {
                        Subject =
                            match subjectAt |> Option.map cell with
                            | Some(DatasetValue.Categorical s)
                            | Some(DatasetValue.Text s) -> s
                            | _ -> ""
                        From = from
                        To = toAt |> Option.bind (cell >> timestamp)
                        Value = ShadowComparison.numberOf (cell valueAt)
                    }))

            let undated = List.length rows - List.length observations

            let bySubject =
                observations
                |> List.groupBy _.Subject
                |> List.map (fun (subject, xs) -> subject, xs |> List.sortBy _.From)
                |> List.sortBy fst

            let distinctBySubject =
                bySubject
                |> List.map (fun (subject, xs) -> subject, xs |> List.distinctBy _.From)

            let pairs =
                distinctBySubject
                |> List.collect (fun (subject, xs) -> List.pairwise xs |> List.map (fun (a, b) -> subject, a, b))

            let spans =
                observations
                |> List.choose (fun o -> o.To |> Option.map (fun t -> (t - o.From).TotalSeconds))

            let intervals = pairs |> List.map (fun (_, a, b) -> (b.From - a.From).TotalSeconds)

            let grain = median (if List.isEmpty spans then intervals else spans)

            let shape = [
                if undated > 0 then
                    sprintf "%d rows carry no period start" undated
                let missingValues =
                    observations |> List.filter (fun o -> o.Value.IsNone) |> List.length

                if missingValues > 0 then
                    sprintf "%d rows carry no numeric value" missingValues
            ]

            let empty = [
                if List.isEmpty observations then
                    "the vintage holds no dated rows"
            ]

            let duplicates =
                bySubject
                |> List.collect (fun (subject, xs) ->
                    xs
                    |> List.countBy _.From
                    |> List.filter (fun (_, n) -> n > 1)
                    |> List.map (fun (from, n) ->
                        sprintf "subject '%s' holds %d rows for the period starting %s" subject n (instant from)))

            let overlaps =
                pairs
                |> List.choose (fun (subject, a, b) ->
                    match a.To with
                    | Some ending when b.From < ending ->
                        Some(
                            sprintf
                                "subject '%s': the period starting %s begins before the one starting %s ends"
                                subject
                                (instant b.From)
                                (instant a.From)
                        )
                    | _ -> None)

            let missing =
                pairs
                |> List.choose (fun (subject, a, b) ->
                    let gap =
                        match a.To, grain with
                        | Some ending, _ -> b.From > ending
                        | None, Some g -> (b.From - a.From).TotalSeconds > 1.5 * g
                        | None, None -> false

                    if gap then
                        Some(
                            sprintf
                                "subject '%s' has no period between %s and %s"
                                subject
                                (instant (a.To |> Option.defaultValue a.From))
                                (instant b.From)
                        )
                    else
                        None)

            let mixedGrain =
                match grain with
                | Some g when g > 0.0 ->
                    observations
                    |> List.choose (fun o ->
                        o.To
                        |> Option.bind (fun t ->
                            let ratio = (t - o.From).TotalSeconds / g

                            if ratio > 1.5 || ratio < 1.0 / 1.5 then
                                Some(
                                    sprintf
                                        "subject '%s': the period starting %s is %.2f times the vintage's usual length"
                                        o.Subject
                                        (instant o.From)
                                        ratio
                                )
                            else
                                None))
                | _ -> []

            let coverage =
                match observations with
                | [] -> []
                | _ ->
                    let earliest = observations |> List.map _.From |> List.min
                    let latest = observations |> List.map _.From |> List.max

                    bySubject
                    |> List.collect (fun (subject, xs) -> [
                        let first = (List.head xs).From
                        let last = (List.last xs).From

                        if first > earliest then
                            sprintf
                                "subject '%s' starts at %s, after the vintage's first period %s"
                                subject
                                (instant first)
                                (instant earliest)

                        if last < latest then
                            sprintf
                                "subject '%s' ends at %s, before the vintage's latest period %s"
                                subject
                                (instant last)
                                (instant latest)
                    ])

            let scaleShift =
                distinctBySubject
                |> List.choose (fun (subject, xs) ->
                    let values = xs |> List.choose _.Value

                    match List.rev values with
                    | latest :: (_ :: _ :: _ as earlier) ->
                        match median (earlier |> List.map abs) with
                        | Some m when m > 0.0 ->
                            let ratio = abs latest / m

                            if ratio > options.ScaleShiftFactor || ratio < 1.0 / options.ScaleShiftFactor then
                                Some(
                                    sprintf
                                        "subject '%s': the latest value %g is %.3g times the median of the earlier ones"
                                        subject
                                        latest
                                        ratio
                                )
                            else
                                None
                        | _ -> None
                    | _ -> None)

            [
                check "shape" VintageQualityKind.Structural shape
                check "empty" VintageQualityKind.Structural empty
                check "duplicate-period" VintageQualityKind.Structural duplicates
                check "overlapping-period" VintageQualityKind.Structural overlaps
                check "missing-period" VintageQualityKind.Advisory missing
                check "mixed-grain" VintageQualityKind.Advisory mixedGrain
                check "coverage-gap" VintageQualityKind.Advisory coverage
                check "scale-shift" VintageQualityKind.Advisory scaleShift
            ]

    /// Does the battery's result refuse the vintage?
    let refuses (checks: VintageQualityCheck list) : bool =
        checks
        |> List.exists (fun c -> c.Kind = VintageQualityKind.Structural && not c.Passed)

    /// The latest period start a vintage's rows hold.
    let latestPeriod (schema: DatasetSchema) (rows: DatasetRow list) : DateTimeOffset option =
        match shapeOf schema with
        | Error _ -> None
        | Ok(fromAt, _, _, _) ->
            rows
            |> List.choose (fun row -> timestamp (List.item fromAt row.Cells))
            |> function
                | [] -> None
                | starts -> Some(List.max starts)

    /// How to read a row's period start, where the vintage declares one.
    let periodStart (schema: DatasetSchema) : (DatasetRow -> DateTimeOffset option) option =
        match shapeOf schema with
        | Error _ -> None
        | Ok(fromAt, _, _, _) -> Some(fun row -> timestamp (List.item fromAt row.Cells))

[<RequireQualifiedAccess>]
module ModelLineRefreshPolicy =

    /// The grant a refresh policy that promotes needs.
    let promotionGrant: ModelTransitionAuthority =
        ModelTransitionAuthority.ofTargets [ ModelArtifactStatus.name ModelArtifactStatus.Approved ]

    /// A policy that refits and records and moves nothing: no band, no
    /// grant, nobody named. Build a real policy from this, so a field added
    /// later defaults safe.
    let create (line: string) (policyId: string) (datasetId: string) (refit: RefitSpec) : ModelLineRefreshPolicy = {
        Line = line
        PolicyId = policyId
        Version = 1
        DeclaredBy = None
        DatasetId = datasetId
        Refit = refit
        Window = RefreshWindow.Expanding
        Cadence = RefitCadence.EveryVintage
        PromoteWhen = []
        RejectUnless = []
        Grant = ModelTransitionAuthority.none
        StalenessLimit = None
        Quality = VintageQuality.defaults
    }

    /// The policy's bands as the promotion policy bound to its line: judged
    /// on the shadow comparison, governing only the line's candidates of the
    /// declared spec.
    let promotionPolicy (policy: ModelLineRefreshPolicy) : PromotionPolicy = {
        PromotionPolicy.create policy.PolicyId with
            Version = policy.Version
            SpecHashes = [ policy.Refit.Spec.SpecHash ]
            Source = PromotionMetricSource.ShadowComparison
            RejectUnless = policy.RejectUnless
            PromoteWhen = policy.PromoteWhen
            Grant = policy.Grant
            Line = Some policy.Line
            DeclaredBy = policy.DeclaredBy
    }

    /// What is wrong with a set of policies, given the datasets the
    /// composition's fact slices materialise. Empty when they compose.
    let malformed (boundDatasets: string list) (policies: ModelLineRefreshPolicy list) : string list = [
        for policy in policies do
            match ModelLine.nameProblem policy.Line with
            | Some reason -> sprintf "line '%s': %s" policy.Line reason
            | None -> ()

            if String.IsNullOrWhiteSpace policy.PolicyId then
                sprintf "line '%s' declares no policy id" policy.Line

            if policy.Version < 1 then
                sprintf "line '%s' declares version %d; versions start at 1" policy.Line policy.Version

            if not (List.contains policy.DatasetId boundDatasets) then
                sprintf "line '%s' watches dataset '%s', which no fact slice materialises" policy.Line policy.DatasetId

            match policy.Window with
            | RefreshWindow.Sliding periods when periods < 1 ->
                sprintf "line '%s' declares a sliding window of %d periods" policy.Line periods
            | _ -> ()

            match policy.Cadence with
            | RefitCadence.AtMostEvery interval when interval <= TimeSpan.Zero ->
                sprintf "line '%s' declares a refit interval that is not positive" policy.Line
            | _ -> ()

            if not (policy.Quality.ScaleShiftFactor > 1.0) then
                sprintf "line '%s' declares a scale-shift factor that is not above 1" policy.Line

        for line, group in policies |> List.groupBy _.Line do
            if List.length group > 1 then
                sprintf "line '%s' is declared %d times" line (List.length group)
    ]

/// Refresh a line, and read its records and its freshness.
[<RequireQualifiedAccess>]
module ModelLineRefresh =

    [<Literal>]
    let RecordDataType = "toolup.modellinerefresh"

    [<Literal>]
    let LineKey = "refresh.line"

    /// The annotation naming the vintage a candidate was refitted on.
    [<Literal>]
    let VintageAnnotation = "modelLine.vintage"

    /// A derived version's metadata: the vintage it was derived from.
    [<Literal>]
    let SourceKey = "refresh.source"

    /// The suffix of the dataset a sliding window is written to.
    [<Literal>]
    let WindowSuffix = ".window"

    /// The suffix of the dataset a shadow holdout is written to.
    [<Literal>]
    let HoldoutSuffix = ".shadow"

    let private records (dataObjects: IDataObjectStore) =
        SidecarStore<ModelLineRefreshRecord>(dataObjects, SidecarStore.json RecordDataType Versioned [ LineKey ])

    /// The record id of one line's refresh on one vintage under one version
    /// of its rules.
    let recordId (scopeId: string) (line: string) (policyVersion: int) (vintage: string) : string =
        Sha256.hexOfUtf8 (sprintf "refresh|scope=%s|line=%s|policy=%d|vintage=%s" scopeId line policyVersion vintage)

    /// Every stored refresh of `line`, oldest first.
    let history (dataObjects: IDataObjectStore) (scopeId: string) (line: string) : Async<ModelLineRefreshRecord list> = async {
        let! found = (records dataObjects).QueryBy(scopeId, LineKey, line)
        return found |> List.filter (fun r -> r.Line = line) |> List.sortBy _.RecordedAt
    }

    let private lineDeps (deps: ModelLineRefreshDeps) : ModelLineDeps = {
        Registry = deps.Registry
        Lines = deps.Lines
        Audit = deps.Audit
        Now = deps.Now
    }

    let private read (datasets: IDatasetStore) (r: DatasetVersionRef) = async {
        match! datasets.GetVersion(r.ScopeId, r.DatasetId, r.Version) with
        | Error e -> return Error(DatasetError.describe e)
        | Ok version ->
            match! DatasetStore.readAll datasets r.ScopeId r.DatasetId r.Version with
            | Error e -> return Error(DatasetError.describe e)
            | Ok(_, rows) -> return Ok(version, rows)
    }

    /// The version `r` names, without its rows; any failure reads as absent.
    let private tryVersion (datasets: IDatasetStore) (r: DatasetVersionRef) = async {
        match! datasets.GetVersion(r.ScopeId, r.DatasetId, r.Version) with
        | Ok version -> return Some version
        | Error _ -> return None
    }

    let private refOf (version: DatasetVersion) : DatasetVersionRef = {
        ScopeId = version.ScopeId
        DatasetId = version.DatasetId
        Version = version.Version
    }

    /// The vintage a version stands for: its recorded source, or itself.
    let private sourceOf (version: DatasetVersion) : string =
        Map.tryFind SourceKey version.Metadata
        |> Option.defaultValue (DatasetVersionRef.key (refOf version))

    /// A version of `datasetId` holding `rows` derived from `source`, written
    /// once: the latest version already derived from `source` is reused.
    let private derive
        (deps: ModelLineRefreshDeps)
        (actor: string)
        (datasetId: string)
        (source: DatasetVersion)
        (extra: Map<string, string>)
        (rows: DatasetRow list)
        : Async<Result<DatasetVersionRef, string>> =
        async {
            let sourceKey = DatasetVersionRef.key (refOf source)

            match! deps.Datasets.GetLatest(source.ScopeId, datasetId) with
            | Ok latest when
                Map.tryFind SourceKey latest.Metadata = Some sourceKey
                && extra |> Map.forall (fun k v -> Map.tryFind k latest.Metadata = Some v)
                ->
                return Ok(refOf latest)
            | Error e when e <> DatasetError.NotFound -> return Error(DatasetError.describe e)
            | _ ->
                let metadata =
                    extra
                    |> Map.add SourceKey sourceKey
                    |> DataProvenanceLabels.writeInto source.Labels

                match!
                    deps.Datasets.Create(source.ScopeId, datasetId, source.Schema, rows, actor, metadata, Versioned)
                with
                | Ok version -> return Ok(refOf version)
                | Error e -> return Error(DatasetError.describe e)
        }

    /// What `line` names now and how old its data are, under `policy`'s
    /// staleness limit.
    let freshness
        (deps: ModelLineRefreshDeps)
        (scopeId: string)
        (policy: ModelLineRefreshPolicy)
        : Async<Result<ModelLineFreshness, ModelLineRefreshError>> =
        async {
            let now = deps.Now()

            let stale (asOf: DateTimeOffset option) =
                match policy.StalenessLimit, asOf with
                | _, None -> true
                | Some limit, Some t -> now - t > limit
                | None, Some _ -> false

            match! ModelLines.resolve (lineDeps deps) scopeId policy.Line now with
            | Ok(ModelLineResolution.Resolved(_, _, key, _)) ->
                match! deps.Registry.Get(scopeId, key) with
                | Error e -> return Error(ModelLineRefreshError.StoreFailure(ModelRegistryError.describe e))
                | Ok artifact ->
                    let trainedOn = DatasetVersionRef.tryParseKey artifact.CompositeKey.DatasetVersion

                    let! asOf = async {
                        match trainedOn with
                        | None -> return None
                        | Some r ->
                            match! tryVersion deps.Datasets r with
                            | None -> return None
                            | Some version ->
                                let source =
                                    Map.tryFind SourceKey version.Metadata
                                    |> Option.bind DatasetVersionRef.tryParseKey

                                let! vintage = async {
                                    match source with
                                    | None -> return Some version
                                    | Some s -> return! tryVersion deps.Datasets s
                                }

                                return
                                    vintage
                                    |> Option.map (fun v ->
                                        match Map.tryFind FactSliceVintage.ReadAtKey v.Metadata with
                                        | Some text ->
                                            match
                                                DateTimeOffset.TryParse(
                                                    text,
                                                    Globalization.CultureInfo.InvariantCulture,
                                                    Globalization.DateTimeStyles.AssumeUniversal
                                                )
                                            with
                                            | true, t -> t
                                            | _ -> v.CreatedAt
                                        | None -> v.CreatedAt)
                    }

                    return
                        Ok {
                            Line = policy.Line
                            Current = Some key
                            TrainedOn = trainedOn
                            DataAsOf = asOf
                            Stale = stale asOf
                        }
            | Ok(ModelLineResolution.NoCurrentArtifact _)
            | Error(ModelLineRefusal.UnknownLine _) ->
                return
                    Ok {
                        Line = policy.Line
                        Current = None
                        TrainedOn = None
                        DataAsOf = None
                        Stale = true
                    }
            | Error refusal -> return Error(ModelLineRefreshError.StoreFailure(ModelLineRefusal.describe refusal))
        }

    /// Steps 3 to 5: the window, the budgeted refit, the registration, the
    /// shadow comparison and the line's promotion policy.
    let private refit
        (deps: ModelLineRefreshDeps)
        (scopeId: string)
        (actor: string)
        (policy: ModelLineRefreshPolicy)
        (record: ModelLineRefreshRecord)
        (vintage: DatasetVersion)
        (rows: DatasetRow list)
        (incumbent: ModelArtifact)
        (trainedVersion: (DatasetVersion * DatasetRow list) option)
        (finish:
            ModelLineRefreshRecord
                -> ModelLineRefreshOutcome
                -> string
                -> Async<Result<ModelLineRefreshRecord, ModelLineRefreshError>>)
        : Async<Result<ModelLineRefreshRecord, ModelLineRefreshError>> =
        async {
            let start =
                VintageQuality.periodStart vintage.Schema |> Option.defaultValue (fun _ -> None)

            let vintageKey = DatasetVersionRef.key (refOf vintage)

            let! input = async {
                match policy.Window with
                | RefreshWindow.Expanding -> return Ok(refOf vintage)
                | RefreshWindow.Sliding periods ->
                    let kept =
                        rows
                        |> List.choose start
                        |> List.distinct
                        |> List.sortDescending
                        |> List.truncate periods
                        |> Set.ofList

                    let windowRows =
                        rows |> List.filter (fun row -> start row |> Option.exists kept.Contains)

                    return!
                        derive
                            deps
                            actor
                            (policy.DatasetId + WindowSuffix)
                            vintage
                            (Map [ "refresh.window", sprintf "sliding-%d" periods ])
                            windowRows
            }

            match input with
            | Error reason -> return Error(ModelLineRefreshError.StoreFailure reason)
            | Ok input ->
                let record = { record with Input = Some input }

                let request: FitRequest = {
                    ScopeId = scopeId
                    DatasetVersion = input
                    SpecRef = policy.Refit.Spec
                    ProviderKind = policy.Refit.ProviderKind
                    Seed = policy.Refit.Seed
                    Gates = policy.Refit.Gates
                    SubmitterClass = SubmitterClass.Scheduled
                }

                let! admitted = async {
                    match deps.Budget with
                    | None -> return Ok None
                    | Some guard ->
                        match!
                            guard.Admit(
                                scopeId,
                                SubmitterClass.Scheduled,
                                record.RecordId,
                                actor,
                                ComputeBudgetSurface.ModelFitEnqueue,
                                Map.empty,
                                None
                            )
                        with
                        | Ok(reservation, _) -> return Ok(Some(guard, reservation))
                        | Error denial -> return Error denial
                }

                match admitted with
                | Error denial ->
                    return! finish record ModelLineRefreshOutcome.BudgetDenied (ComputeBudgetPolicy.describe denial)
                | Ok reservation ->
                    let! fitted = ModelFitEnvelope.runFit deps.Fits deps.Audit request

                    match reservation, fitted with
                    | Some(guard, r), Ok _ -> do! guard.Settle r
                    | Some(guard, r), Error _ -> do! guard.Release r
                    | None, _ -> ()

                    match fitted with
                    | Error(ModelFitError.ProviderRefused _ as e) ->
                        return! finish record ModelLineRefreshOutcome.FitRefused (ModelFitError.describe e)
                    | Error e -> return! finish record ModelLineRefreshOutcome.FitFailed (ModelFitError.describe e)
                    | Ok outcome ->
                        let annotations =
                            Map [ PromotionPolicy.LineAnnotation, policy.Line; VintageAnnotation, vintageKey ]

                        match!
                            deps.Registry.Register(
                                scopeId,
                                outcome,
                                actor,
                                annotations,
                                sprintf "refit of line '%s' on %s" policy.Line vintageKey
                            )
                        with
                        | Error e ->
                            return! finish record ModelLineRefreshOutcome.FitFailed (ModelRegistryError.describe e)
                        | Ok candidate ->
                            let record = {
                                record with
                                    CandidateKeyHash = Some candidate.CompositeKey.Hash
                            }

                            let failedGates =
                                candidate.GateVerdicts |> List.filter (fun v -> not v.Passed) |> List.map _.Name

                            if not (List.isEmpty failedGates) then
                                return!
                                    finish
                                        record
                                        ModelLineRefreshOutcome.GateFailed
                                        (sprintf "the refit failed its gates: %s" (String.concat ", " failedGates))
                            else
                                // The holdout: the vintage's periods after the
                                // last one the current artifact was fitted on.
                                let after =
                                    trainedVersion
                                    |> Option.bind (fun (version, trainedRows) ->
                                        VintageQuality.latestPeriod version.Schema trainedRows)

                                let holdoutRows =
                                    match after with
                                    | None -> []
                                    | Some last ->
                                        rows |> List.filter (fun row -> start row |> Option.exists (fun t -> t > last))

                                let! comparison = async {
                                    match holdoutRows with
                                    | [] ->
                                        return
                                            Error "the vintage holds no period the line's current artifact did not see"
                                    | _ ->
                                        match!
                                            derive
                                                deps
                                                actor
                                                (policy.DatasetId + HoldoutSuffix)
                                                vintage
                                                (Map [ "refresh.after", (Option.get after).UtcDateTime.ToString "o" ])
                                                holdoutRows
                                        with
                                        | Error reason -> return Error reason
                                        | Ok holdout ->
                                            match!
                                                ShadowComparisons.compare
                                                    deps.Evaluations
                                                    deps.Registry
                                                    deps.Datasets
                                                    deps.DataObjects
                                                    deps.Now
                                                    {
                                                        ScopeId = scopeId
                                                        CandidateKeyHash = candidate.CompositeKey.Hash
                                                        IncumbentKeyHash = incumbent.CompositeKey.Hash
                                                        Holdout = holdout
                                                        ComparedBy = actor
                                                    }
                                            with
                                            | Ok c -> return Ok(holdout, c)
                                            | Error e -> return Error(EvaluationError.describe e)
                                }

                                let record =
                                    match comparison with
                                    | Ok(holdout, c) -> {
                                        record with
                                            Holdout = Some holdout
                                            ComparisonId = Some c.ComparisonId
                                      }
                                    | Error _ -> record

                                let evaluator =
                                    ModelPromotionPolicyEvaluator.create
                                        [ ModelLineRefreshPolicy.promotionPolicy policy ]
                                        {
                                            Registry = deps.Registry
                                            Evaluations = Some deps.Evaluations
                                            DataObjects = deps.DataObjects
                                            Audit = deps.Audit
                                            Now = deps.Now
                                            Lines = Some deps.Lines
                                        }

                                match! evaluator.Evaluate(scopeId, candidate.CompositeKey.Hash) with
                                | Error e -> return Error(ModelLineRefreshError.PromotionFailure e)
                                | Ok decision ->
                                    let detail =
                                        match comparison with
                                        | Error reason -> sprintf "%s (no shadow comparison: %s)" decision.Reason reason
                                        | Ok _ -> decision.Reason

                                    let outcome =
                                        match
                                            PromotionPolicyVerdict.parse decision.Verdict, decision.TransitionApplied
                                        with
                                        | Some PromotionPolicyVerdict.AutoPromote, true ->
                                            ModelLineRefreshOutcome.Promoted
                                        | Some PromotionPolicyVerdict.Reject, true -> ModelLineRefreshOutcome.Rejected
                                        | _ -> ModelLineRefreshOutcome.Queued

                                    let detail =
                                        if decision.TransitionRefusal = "" then
                                            detail
                                        else
                                            sprintf "%s; %s" detail decision.TransitionRefusal

                                    return! finish record outcome detail
        }

    /// Refresh `policy`'s line on the latest vintage of its dataset, as
    /// `actor`: the stored record when this vintage was already refreshed
    /// under these rules, else the loop, recorded.
    let refresh
        (deps: ModelLineRefreshDeps)
        (scopeId: string)
        (actor: string)
        (policy: ModelLineRefreshPolicy)
        : Async<Result<ModelLineRefreshRecord, ModelLineRefreshError>> =
        let store = records deps.DataObjects

        let save (record: ModelLineRefreshRecord) = async {
            match!
                store.Save(scopeId, record.RecordId, SidecarStore.encode record, actor, Map [ LineKey, record.Line ])
            with
            | Ok _ -> return Ok record
            | Error e -> return Error(ModelLineRefreshError.StoreFailure(sprintf "%A" e))
        }

        let blank (recordId: string) (vintage: DatasetVersion option) : ModelLineRefreshRecord = {
            RecordId = recordId
            ScopeId = scopeId
            Line = policy.Line
            PolicyId = policy.PolicyId
            PolicyVersion = policy.Version
            Vintage = vintage |> Option.map refOf
            VintageAddress =
                vintage
                |> Option.bind (fun v -> Map.tryFind FactSliceVintage.AddressKey v.Metadata)
                |> Option.defaultValue ""
            Quality = []
            Input = None
            IncumbentKeyHash = None
            CandidateKeyHash = None
            Holdout = None
            ComparisonId = None
            Outcome = ModelLineRefreshOutcome.NoVintage
            Detail = ""
            RecordedAt = deps.Now()
        }

        let finish (record: ModelLineRefreshRecord) outcome detail =
            save {
                record with
                    Outcome = outcome
                    Detail = detail
                    RecordedAt = deps.Now()
            }

        async {
            match ModelLineRefreshPolicy.malformed [ policy.DatasetId ] [ policy ] with
            | reason :: _ -> return Error(ModelLineRefreshError.Malformed reason)
            | [] ->
                match! deps.Datasets.GetLatest(scopeId, policy.DatasetId) with
                | Error DatasetError.NotFound ->
                    return
                        Ok {
                            blank "" None with
                                Detail = sprintf "dataset '%s' has no vintage" policy.DatasetId
                        }
                | Error e -> return Error(ModelLineRefreshError.StoreFailure(DatasetError.describe e))
                | Ok vintage ->
                    let vintageKey = DatasetVersionRef.key (refOf vintage)
                    let id = recordId scopeId policy.Line policy.Version vintageKey
                    let record = blank id (Some vintage)

                    match! store.Get(scopeId, id) with
                    | Ok stored when ModelLineRefreshOutcome.isFinal stored.Outcome -> return Ok stored
                    | _ ->
                        match! ModelLines.resolve (lineDeps deps) scopeId policy.Line (deps.Now()) with
                        | Error(ModelLineRefusal.UnknownLine _)
                        | Ok(ModelLineResolution.NoCurrentArtifact _) ->
                            return!
                                finish
                                    record
                                    ModelLineRefreshOutcome.NoIncumbent
                                    (sprintf
                                        "line '%s' names no artifact; its first promotion is a person's"
                                        policy.Line)
                        | Error refusal ->
                            return Error(ModelLineRefreshError.StoreFailure(ModelLineRefusal.describe refusal))
                        | Ok(ModelLineResolution.Resolved(_, _, incumbentKey, _)) ->
                            let record = {
                                record with
                                    IncumbentKeyHash = Some incumbentKey
                            }

                            match! deps.Registry.Get(scopeId, incumbentKey) with
                            | Error e -> return Error(ModelLineRefreshError.StoreFailure(ModelRegistryError.describe e))
                            | Ok incumbent ->
                                let trainedOn = DatasetVersionRef.tryParseKey incumbent.CompositeKey.DatasetVersion

                                let! trainedVersion = async {
                                    match trainedOn with
                                    | None -> return None
                                    | Some r ->
                                        match! read deps.Datasets r with
                                        | Ok(version, rows) -> return Some(version, rows)
                                        | Error _ -> return None
                                }

                                let! lastRefit = async {
                                    match policy.Cadence with
                                    | RefitCadence.EveryVintage -> return None
                                    | RefitCadence.AtMostEvery _ ->
                                        let! past = history deps.DataObjects scopeId policy.Line

                                        return
                                            past
                                            |> List.filter (fun r -> r.CandidateKeyHash.IsSome)
                                            |> List.tryLast
                                            |> Option.map _.RecordedAt
                                }

                                match trainedVersion, policy.Cadence, lastRefit with
                                | Some(version, _), _, _ when sourceOf version = vintageKey ->
                                    return!
                                        finish
                                            record
                                            ModelLineRefreshOutcome.UpToDate
                                            (sprintf "the line's current artifact was fitted on %s" vintageKey)
                                | _, RefitCadence.AtMostEvery interval, Some last when deps.Now() - last < interval ->
                                    return!
                                        finish
                                            record
                                            ModelLineRefreshOutcome.Deferred
                                            (sprintf
                                                "the line last refitted at %s, within its refit interval"
                                                (last.ToString "o"))
                                | _ ->
                                    match! read deps.Datasets (refOf vintage) with
                                    | Error reason -> return Error(ModelLineRefreshError.StoreFailure reason)
                                    | Ok(_, rows) ->
                                        let quality = VintageQuality.run policy.Quality vintage.Schema rows

                                        let record = { record with Quality = quality }

                                        if VintageQuality.refuses quality then
                                            let failed =
                                                quality
                                                |> List.filter (fun c ->
                                                    c.Kind = VintageQualityKind.Structural && not c.Passed)
                                                |> List.map _.Name
                                                |> String.concat ", "

                                            return!
                                                finish
                                                    record
                                                    ModelLineRefreshOutcome.VintageRefused
                                                    (sprintf "the vintage failed structural checks: %s" failed)
                                        else
                                            return!
                                                refit
                                                    deps
                                                    scopeId
                                                    actor
                                                    policy
                                                    record
                                                    vintage
                                                    rows
                                                    incumbent
                                                    trainedVersion
                                                    finish
        }

/// What a refresh job carries: the line to refresh.
type ModelLineRefreshJobPayload = { Line: string }

/// The job that refreshes a line, and the trigger that enqueues it when the
/// slice job mints a vintage of the line's dataset. A deployment may also
/// schedule the job on a cadence of its own (`registrationFor` with a cron
/// trigger): a vintage already refreshed costs a read.
[<RequireQualifiedAccess>]
module ModelLineRefreshJob =

    /// The scheduler handler name.
    [<Literal>]
    let HandlerName = "_facts.model-line-refresh"

    /// The principal the trigger schedules as, recorded on every refit,
    /// comparison and record.
    [<Literal>]
    let Actor = "model-line-refresh-trigger"

    /// The job for one line under `trigger`. Idempotency keys on the line
    /// and `cause`, so a replayed cause coalesces.
    let registrationFor (scopeId: string) (line: string) (cause: string) (trigger: Trigger) : JobRegistration = {
        ScopeId = scopeId
        Handler = HandlerName
        Payload = JobPayload.serialise { Line = line }
        Trigger = trigger
        Idempotency =
            Some {
                Key =
                    sprintf
                        "model-line-refresh-%s"
                        ((CanonicalFrame.digest [ "model-line-refresh"; line; cause ]).Substring(0, 24))
                TtlSeconds = 3600
            }
        RetryPolicy = JobRetryPolicy.defaults
        ShardKey = Some line
        Precision = JobPrecision.Minute
        CreatedBy = Actor
        Tags = Map.ofList [ "origin", "model-line-refresh"; "line", line ]
    }

    /// The job: refresh the payload's line under the job's resolved scope.
    /// A refresh that records an outcome succeeds, whatever the outcome; a
    /// store that could not answer is retried.
    let job (policies: ModelLineRefreshPolicy list) (deps: ModelLineRefreshDeps) : RunJob<ModelLineRefreshJobPayload> =
        RunJob.ofPayload HandlerName (fun ctx payload -> async {
            match policies |> List.tryFind (fun p -> p.Line = payload.Line) with
            | None ->
                return Error(RunFailure.Terminal(sprintf "no refresh policy is declared for line '%s'" payload.Line))
            | Some _ when ctx.Scope.IsAnonymous ->
                return
                    Error(
                        RunFailure.Terminal
                            "a model line refresh must run under a resolved scope; this one runs anonymous"
                    )
            | Some policy ->
                match! ModelLineRefresh.refresh deps ctx.Scope.ScopeId Actor policy with
                | Ok _ -> return Ok()
                | Error(ModelLineRefreshError.Malformed _ as e) ->
                    return Error(RunFailure.Terminal(ModelLineRefreshError.describe e))
                | Error e -> return Error(RunFailure.Retryable(ModelLineRefreshError.describe e))
        })

    /// The slice job's hook: enqueue the refresh of every line watching the
    /// dataset a vintage was minted for, under the vintage's scope, on the
    /// scheduler the slice job runs on. A refusal is logged at Warning and
    /// never reaches the slice job.
    let onMinted
        (policies: ModelLineRefreshPolicy list)
        (jobs: IJobScheduler)
        (logger: ILogger)
        (scope: ResolvedScope)
        (binding: FactSliceVintageBinding)
        (version: DatasetVersion)
        : Async<unit> =
        async {
            let refused (line: string) (reason: string) =
                logger.Warn(
                    sprintf "[ModelLineRefresh] line '%s' on vintage %s: %s" line (string version.Version) reason
                )

            for policy in policies |> List.filter (fun p -> p.DatasetId = binding.DatasetId) do
                let cause = sprintf "%s@v%d" version.DatasetId version.Version
                let registration = registrationFor scope.ScopeId policy.Line cause Trigger.Manual

                match! Async.Catch(jobs.Schedule(scope, registration)) with
                | Choice1Of2(Ok(Scheduled jobId)) ->
                    match! jobs.TriggerOnce(scope.ScopeId, jobId, UserId Actor) with
                    | Ok() -> ()
                    | Error refusal -> refused policy.Line (TriggerError.message refusal)
                | Choice1Of2(Ok(Coalesced _)) -> ()
                | Choice1Of2(Error refusal) ->
                    refused policy.Line (sprintf "the scheduler refused the job (%A)" refusal)
                | Choice2Of2 ex -> refused policy.Line (sprintf "scheduling threw (%s)" ex.Message)
        }

    /// Register the job handler with the composed scheduler at startup.
    let hostedService
        (declaration: ModelLineRefreshDeclaration)
        (sp: IServiceProvider)
        : Microsoft.Extensions.Hosting.IHostedService =
        { new Microsoft.Extensions.Hosting.IHostedService with
            member _.StartAsync(_ct) =
                match sp.GetService(typeof<IJobScheduler>) with
                | :? IJobScheduler as scheduler ->
                    let logger = sp.GetRequiredService<ILogger>()

                    scheduler.RegisterHandler(
                        HandlerName,
                        RunJob.handler logger (job declaration.Policies (declaration.Deps sp))
                    )
                | _ -> ()

                Threading.Tasks.Task.CompletedTask

            member _.StopAsync(_ct) = Threading.Tasks.Task.CompletedTask
        }