// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.Platform.Tests.InProcess.ForecastWithModelToolTests

open System
open System.Text.Json
open Expecto
open Fuaran.Compute
open Microsoft.AspNetCore.Http
open Microsoft.Extensions.DependencyInjection
open ToolUp.Remoting.Json.SystemTextJson
open ToolUp.Platform
open ToolUp.Platform.Grounding
open ToolUp.Platform.Narrative
open ToolUp.Platform.Secrets
open ToolUp.Platform.VectorKnowledgeTypes
open ToolUp.ArtefactSigning
open Fuaran.Facts
open ToolUp.Facts
open ToolUp.Platform.Tests
open ToolUp.Platform.Tests.Contracts.InMemoryBlobStorage
open ToolUp.Platform.Infra
open ToolUp.Platform.Infra.DataObjectStore
open ToolUp.Platform.Jobs
open ToolUp.Platform.Audit
open ToolUp.Platform.Compose
open ToolUp.Platform.Testing

// ─── Forecasts from an approved, Compute-native model ───────────────────
//
// A model of demand against planned spend, fitted by the Compute fit
// provider on a hand-built vintage, approved and promoted onto the line
// `demand`. The planned spend for the periods ahead is held as facts, which
// are the model's input. Everything runs on one test clock, so a promotion,
// the inputs and the gate can happen in order.

let private lineName = "demand"
let private t0 = DateTime(2026, 2, 1, 0, 0, 0, DateTimeKind.Utc)

let private acme: SubjectRef = {
    Hierarchy = "brand"
    Path = [ "acme" ]
}

let private entry: ModelForecastLine = {
    Line = lineName
    Metric = "units"
    Period = ForecastPeriod.Month
    MaximumHorizon = 3
    Inputs = [ "spend" ]
    Label = "Forecast"
    Rounding = {
        Places = 1
        Mode = CalculationRoundingMode.HalfEven
    }
    Format = CalculationFormat.Number
}

type private World = {
    Store: IFactStore
    Disclosure: IFactDisclosureGate
    Issuer: IGroundingCertificateIssuer
    Scope: ResolvedScope
    Clock: DateTime ref
    Registry: IModelRegistry
    Lines: IModelLineStore
    Artifacts: IDataObjectStore
    Datasets: IDatasetStore
    Fits: ModelFitProviderRegistry
    Audit: TestAuditLog
    Events: IEventStore
}

/// A world whose disclosure gate is `gateOf` over its store and events.
let private worldWith (gateOf: IFactStore -> IEventStore -> IFactDisclosureGate) : World =
    let clock = ref t0
    let events = InMemoryEventStore.InMemoryEventStore() :> IEventStore

    let store =
        BlobFactStore(InMemoryBlobStorage(), events, None, (fun () -> clock.Value)) :> IFactStore

    let lineage = LineageStore.EventStoreLineageStore(events) :> ILineageStore

    let graph =
        ProvenanceGraph.createWithFacts lineage (FactStoreEvidenceSource.create store)

    let disclosure = gateOf store events
    let secrets = Fakes.TestSecretStore() :> ISecretStore

    let signer =
        DefaultArtefactSigner.createSystem secrets (NoOpAuditLog() :> IAuditLog) "grounding-model-fcst" Ed25519

    let dataObjects = DataObjectStore(InMemoryBlobStorage()) :> IDataObjectStore
    let datasets = BlobDatasetStore.create dataObjects
    let audit = TestAuditLog()
    let provider = ComputeFitModelProvider(datasets, dataObjects)

    {
        Store = store
        Disclosure = disclosure
        Issuer = GroundingCertificate.createIssuer graph store disclosure events (Some signer)
        Scope = TestScope.resolved ("team-" + Guid.NewGuid().ToString "N")
        Clock = clock
        Registry = BlobModelRegistry.create dataObjects audit
        Lines = InMemoryModelLineStore() :> IModelLineStore
        Artifacts = dataObjects
        Datasets = datasets
        Fits = ModelFitProviderRegistry [ provider :> IModelFitProvider ]
        Audit = audit
        Events = events
    }

let private world () : World = worldWith FactDisclosureGate.create

let private now (w: World) () = DateTimeOffset(w.Clock.Value)

let private deps (w: World) : ModelForecastDeps = {
    Registry = w.Registry
    Lines = w.Lines
    Artifacts = w.Artifacts
    Audit = w.Audit
    Budget = None
    Now = now w
    Monitoring = None
}

let private lineDeps (w: World) : ModelLineDeps = {
    Registry = w.Registry
    Lines = w.Lines
    Audit = w.Audit
    Now = now w
}

let private bound (w: World) (allow: ModelForecastLine list) : BoundModelForecasts = { Allow = allow; Deps = deps w }

let private ok =
    function
    | Ok v -> v
    | Error e -> failtestf "expected Ok; got %A" e

let private column name dtype role : DatasetColumn = {
    Name = name
    DType = dtype
    Nullable = false
    Role = role
}

let private schema: DatasetSchema = {
    Columns = [
        column "subject" DatasetDType.Categorical DatasetColumnRole.PanelUnit
        column "period_from" DatasetDType.Timestamp DatasetColumnRole.PanelPeriod
        column "period_to" DatasetDType.Timestamp DatasetColumnRole.Plain
        column "spend" DatasetDType.Decimal DatasetColumnRole.Plain
        column "units" DatasetDType.Float DatasetColumnRole.Target
    ]
}

let private month (m: int) =
    DateTimeOffset(2025, 1, 1, 0, 0, 0, TimeSpan.Zero).AddMonths(m - 1)

/// `units = 5 + slope·spend`, with a residual alternating in sign, for
/// `subject`; spend runs from 7 to 14.
let private rowsOf (subject: string) (slope: float) : DatasetRow list = [
    for m in 1..8 ->
        {
            Cells = [
                DatasetValue.Categorical subject
                DatasetValue.Timestamp(month m)
                DatasetValue.Timestamp(month (m + 1))
                DatasetValue.Decimal(DatasetDecimal.tryParse (string (m + 6)) |> Option.get)
                DatasetValue.Float(5.0 + slope * float (m + 6) + (if m % 2 = 0 then 0.5 else -0.5))
            ]
        }
]

let private rows (slope: float) = rowsOf "north" slope

let private pipeline: Transform list = [ Fit(FitSpec.ols "units" [ "spend", Col "spend" ]) ]

/// A vintage of `training`.
let private vintageOf (w: World) (training: DatasetRow list) = async {
    match! w.Datasets.Create(w.Scope.ScopeId, "demand-slice", schema, training, "u1", Map.empty, Versioned) with
    | Error e -> return failtestf "vintage failed: %s" (DatasetError.describe e)
    | Ok version ->
        return {
            ScopeId = version.ScopeId
            DatasetId = version.DatasetId
            Version = version.Version
        }
}

/// `pipeline` fitted on `vintage`, as the fit envelope answers it.
let private fitOver (w: World) (pipeline: Transform list) (vintage: DatasetVersionRef) = async {
    let request =
        ok (ComputeFitModelProvider.request vintage pipeline [] SubmitterClass.Human)

    let! outcome = ModelFitEnvelope.runFit w.Fits w.Audit request
    return ok outcome
}

/// `pipeline` fitted on a new vintage of `training`.
let private fitOn (w: World) (pipeline: Transform list) (training: DatasetRow list) = async {
    let! vintage = vintageOf w training
    return! fitOver w pipeline vintage
}

/// `outcome` registered and approved.
let private approvedFrom (w: World) (outcome: FitOutcome) = async {
    let! artifact = w.Registry.Register(w.Scope.ScopeId, outcome, "owner-1", Map.empty, "")
    let artifact = ok artifact

    let! approved =
        w.Registry.TransitionStatus(
            w.Scope.ScopeId,
            artifact.CompositeKey.Hash,
            ModelArtifactStatus.Approved,
            Owner,
            UserId "owner-1"
        )

    return ok approved
}

/// An artifact fitted on a vintage of `rows slope`, registered and approved;
/// `provider` re-keys it as another provider's.
let private approvedArtifact (w: World) (slope: float) (provider: string option) = async {
    let! outcome = fitOn w pipeline (rows slope)

    let outcome =
        match provider with
        | None -> outcome
        | Some id ->
            let k = outcome.CompositeKey

            {
                outcome with
                    CompositeKey = FitCompositeKey.compute k.SpecHash k.DatasetVersion k.Seed id "1.0"
            }

    return! approvedFrom w outcome
}

let private promote (w: World) (line: string) (artifact: ModelArtifact) = async {
    let! promoted =
        ModelLines.promote (lineDeps w) w.Scope.ScopeId ModelTransitionAuthority.full {
            Line = line
            ArtifactKey = artifact.CompositeKey.Hash
            Author = ModelTransitionAuthor.LocalUser(UserId "owner-1", Owner)
            Reason = None
        }

    ok promoted |> ignore
}

let private monthPeriod (label: string) : TemporalExtent =
    let index =
        ForecastPeriodIndex.tryParse ForecastPeriod.Month label
        |> Option.defaultWith (fun () -> failtestf "'%s' is not a month" label)

    KernelFixtures.period
        (ForecastPeriodIndex.start ForecastPeriod.Month index)
        (ForecastPeriodIndex.start ForecastPeriod.Month (index + 1L))
        (Some label)

/// The planned spend for `label`.
let private spend (w: World) (label: string) (value: decimal) (disclosure: Disclosure) : Fact =
    let draft: FactDraft = {
        Subject = acme
        Metric = MetricRef "spend"
        Value = KernelFixtures.scalar value
        Period = monthPeriod label
        Method = HumanAsserted "planner"
        Evidence = {
            ResultRef = None
            InputHashes = []
            TriggerRef = None
        }
        Confidence = None
        Disclosure = disclosure
    }

    match w.Store.Assert(w.Scope, draft) |> Async.RunSynchronously with
    | Ok fact -> fact
    | Error e -> failtestf "assert failed: %s" (FactStoreError.describe e)

let private series: ForecastSeries = { Metric = "units"; Subject = acme }

/// A line `demand` naming an approved artifact, promoted at t0, and the
/// planned spend from 2026-03 on, `values`, asserted a day later.
let private seededWith (values: decimal list) =
    let w = world ()
    let artifact = approvedArtifact w 3.0 None |> Async.RunSynchronously
    promote w lineName artifact |> Async.RunSynchronously
    w.Clock.Value <- t0.AddDays 1.0

    let inputs =
        values
        |> List.mapi (fun k value -> spend w (sprintf "2026-%02d" (k + 3)) value Surfaceable)

    w, artifact, inputs

/// The line with the planned spend for 2026-03 (10) and 2026-04 (12).
let private seeded () = seededWith [ 10m; 12m ]

let private compute (w: World) (allow: ModelForecastLine list) (line: string) (horizon: int) =
    ModelForecasts.compute (bound w allow) w.Store w.Disclosure w.Scope "analyst" line series "2026-02" horizon
    |> Async.RunSynchronously

let private refusalOf result =
    match result with
    | Error refusal -> refusal
    | Ok(record: ModelForecastRecord) -> failtestf "must be refused, got %s" record.Record.Reference

let private rederiveWith (models: BoundModelForecasts) (w: World) (surface: FactEgressSurface) (reference: string) =
    ModelForecasts.rederive
        models
        w.Store
        w.Disclosure
        w.Scope
        "reader"
        surface
        (reference.Substring(DeclaredForecast.ReferenceKind.Length + 1))
    |> Async.RunSynchronously

let private rederive (w: World) (allow: ModelForecastLine list) = rederiveWith (bound w allow) w

let private gateOver (w: World) (allow: ModelForecastLine list) =
    FactNarrativeGroundingGate(
        w.Store,
        w.Disclosure,
        None,
        [],
        w.Issuer,
        NarrativeGrounding.defaultPolicy,
        NarrativeCalculations.empty,
        NarrativeForecasts.empty,
        Some(bound w allow)
    )
    :> INarrativeGroundingGate

let private stating (value: string) (reference: string) : NarrativeDocument = {
    Title = "Demand outlook"
    Subtitle = None
    Sections = [
        {
            Id = "summary"
            Heading = "Next month"
            Subheading = None
            Elements = [
                NarrativeElement.Paragraph [
                    InlineSpan.Text "Demand is expected to rise: "
                    InlineSpan.Metric("forecast", value, Some reference)
                    InlineSpan.Text "."
                ]
            ]
        }
    ]
    Provenance = None
    Lang = None
    CanonicalUrl = None
}

let private checkAt (w: World) (gate: INarrativeGroundingGate) (surface: FactEgressSurface) document =
    gate.Check(w.Scope, "reader", surface, document) |> Async.RunSynchronously

let private reasonsOf (verdict: NarrativeGroundingVerdict) : GroundingOffenceReason list =
    match verdict with
    | Ungrounded offences -> offences |> List.map _.Reason
    | other -> failtestf "must be ungrounded, got %A" other

/// Forecast once through the tool as the registry runs it (`createTool`),
/// declaring `definition`'s effects, charged to a compute budget with an
/// allowance of five, under a request with or without enforcement of the
/// declared spend. The tool's answer and what the budget was charged.
let private forecastThroughRegistry (enforced: bool) (definition: AIToolDefinition) = async {
    let w, _, _ = seeded ()
    let budgets = InMemoryComputeBudgetStore() :> IComputeBudgetStore

    let! _ =
        budgets.SetBudget(
            w.Scope.ScopeId,
            ComputeBudget.create BudgetPeriod.Perpetual (ComputeBudgetLimits.allowance 5M)
        )

    let charged = {
        bound w [ entry ] with
            Deps = {
                deps w with
                    Budget = Some(ComputeBudgetGuard budgets)
            }
    }

    let tool =
        ToolUp.AI.AIToolRegistry.createTool definition (fun _ args ->
            ModelForecasts.executeWith charged w.Store w.Disclosure w.Scope "analyst" args)

    let services = ServiceCollection()

    if enforced then
        DeclaredSpend.enforce services |> ignore

    let request = DefaultHttpContext(RequestServices = services.BuildServiceProvider())

    let! text =
        tool.Execute
            request
            """{"line":"demand","metric":"units","subject_hierarchy":"brand","subject_path":"acme","after":"2026-02","horizon":1}"""

    let! usage = budgets.ReadUsage(w.Scope.ScopeId, BudgetPeriod.key BudgetPeriod.Perpetual (w.Clock.Value))
    return JsonDocument.Parse text, usage.Spent
}

let toolTests =
    testList "the forecast_with_model tool" [

        testCase "an empty allowlist offers no tool: default deny"
        <| fun () ->
            let declared: ModelForecastsDeclaration = {
                Allow = []
                Deps = fun _ -> failtest "an empty allowlist builds no substrate"
            }

            Expect.isEmpty (ModelForecasts.tools declared) "no tool is offered"

            Expect.equal
                (ModelForecasts.tools { declared with Allow = [ entry ] }
                 |> List.map (fst >> _.Name))
                [ ModelForecasts.ToolName ]
                "an allowed line offers the tool"

        testCase
            "the tool declares the compute budget's spend beside read-and-compute; the plain forecast tool charges nothing"
        <| fun () ->
            Expect.equal
                (ModelForecasts.definition [ entry ]).Effects
                (ToolEffectDeclaration.declare [ ReadFacts; ComputeFacts; Spend ComputeBudget.Domain ])
                "forecast_with_model reads facts, computes, and spends the compute budget"

            Expect.equal
                (NarrativeForecasts.definition NarrativeForecasts.empty).Effects
                (ToolEffectDeclaration.declare [ ReadFacts; ComputeFacts ])
                "the plain forecast tool reads facts and computes, and spends nothing"

        testCase
            "a policy bounded to the read-only classes neither lists nor dispatches the tool; one admitting the spend does"
        <| fun () ->
            let definition = ModelForecasts.definition [ entry ]
            let caller = AccessContexts.forSubject (AuthenticatedUser "analyst")
            let everyGrantLive (_: string) = true

            let listedUnder policy =
                let registry = ToolUp.AI.AIToolRegistry.AIToolRegistry policy

                registry.RegisterAll [
                    ToolUp.AI.AIToolRegistry.createTool definition (fun _ _ -> async { return "{}" })
                ]

                registry.ListAccessible(caller, everyGrantLive) |> List.map _.Definition.Name

            let decidedUnder policy =
                ToolUp.AI.AIToolRegistry.ToolGate.decide caller everyGrantLive policy definition

            let readOnly = ToolUp.AI.AIToolRegistry.ToolPolicy.readOnly

            Expect.isEmpty (listedUnder readOnly) "a read-only policy does not list it"

            Expect.equal
                (decidedUnder readOnly)
                (ToolUp.AI.AIToolRegistry.ToolRefusedEffects [ Spend ComputeBudget.Domain ])
                "and refuses its dispatch, naming the spend"

            let spending =
                ToolUp.AI.AIToolRegistry.ToolPolicy.bounded (
                    Set.toList ToolEffectClass.readOnly @ [ ToolEffectClass.Spend ]
                )

            Expect.equal (listedUnder spending) [ ModelForecasts.ToolName ] "a policy admitting the spend lists it"
            Expect.equal (decidedUnder spending) ToolUp.AI.AIToolRegistry.ToolAdmitted "and dispatches it"

        testCase "each scoring call is charged to the compute budget, and the gate's re-score is not"
        <| fun () ->
            let w, _, _ = seeded ()
            let budgets = InMemoryComputeBudgetStore() :> IComputeBudgetStore

            budgets.SetBudget(
                w.Scope.ScopeId,
                {
                    Period = BudgetPeriod.Perpetual
                    Limits = {
                        ComputeBudgetLimits.unrestricted with
                            PeriodAllowance = 2M
                    }
                    ClassLimits = Map.empty
                }
            )
            |> Async.RunSynchronously
            |> ignore

            let charged = {
                bound w [ entry ] with
                    Deps = {
                        deps w with
                            Budget = Some(ComputeBudgetGuard budgets)
                    }
            }

            let scored () =
                ModelForecasts.compute charged w.Store w.Disclosure w.Scope "analyst" lineName series "2026-02" 2
                |> Async.RunSynchronously

            let tool = scored () |> ok

            for _ in 1..3 do
                match rederiveWith charged w FactToolResult tool.Record.Reference with
                | ModelForecastHolds _ -> ()
                | other -> failtestf "the gate's re-score must hold, got %A" other

            scored () |> ok |> ignore

            match scored () with
            | Error(ModelForecastRefusal.BudgetDenied _) -> ()
            | other -> failtestf "the third scoring call must be refused by the budget, got %A" other

        testCaseAsync
            "held to the spend it declares or not, the registered tool charges the compute budget and forecasts"
            (async {
                for enforced in [ false; true ] do
                    let! answer, spent = forecastThroughRegistry enforced (ModelForecasts.definition [ entry ])

                    Expect.isFalse
                        (answer.RootElement.TryGetProperty "error" |> fst)
                        $"the forecast is served (enforced: {enforced})"

                    Expect.equal spent 1M $"and its scoring call charged the budget it declares (enforced: {enforced})"
            })

        testCaseAsync
            "held to its declared spend, a tool re-declared to spend another budget is refused by name and charges nothing; unheld, it forecasts as before"
            (async {
                let redeclared = {
                    ModelForecasts.definition [ entry ] with
                        Effects = ToolEffectDeclaration.declare [ ReadFacts; ComputeFacts; Spend "ai-tokens" ]
                }

                let! heldAnswer, heldSpent = forecastThroughRegistry true redeclared

                match heldAnswer.RootElement.TryGetProperty "error" with
                | true, error ->
                    let reason = error.GetString()
                    Expect.stringContains reason ModelForecasts.ToolName "the refusal names the tool"
                    Expect.stringContains reason ComputeBudget.Domain "and the budget it charged"
                | _ -> failtest "a charge to an undeclared budget must be refused when enforcement is on"

                Expect.equal heldSpent 0M "nothing was charged"

                let! unheldAnswer, unheldSpent = forecastThroughRegistry false redeclared
                Expect.isFalse (unheldAnswer.RootElement.TryGetProperty "error" |> fst) "unheld, it forecasts"
                Expect.equal unheldSpent 1M "and charges as before"
            })

        testCase "an approved, allowlisted Compute-native artifact forecasts from its inputs"
        <| fun () ->
            let w, artifact, inputs = seeded ()
            let record = compute w [ entry ] lineName 2 |> ok

            Expect.equal record.Line lineName "the line it took"
            Expect.equal record.Artifact artifact.CompositeKey "the artifact the line names"
            Expect.equal record.Record.Inputs (inputs |> List.map _.FactId) "its inputs, in period order"
            Expect.equal record.Record.AsOf (inputs |> List.map _.AsOf |> List.max) "the latest input's as-of"

            Expect.stringStarts
                record.Record.Reference
                (sprintf "fcst:%s@1/units~brand~acme/2026-02..2026-02/2/" lineName)
                "a line's reference names the line and its promotion"

            let points = record.Record.Points |> List.map (fun p -> p.Period, p.Display)
            Expect.equal (points |> List.map fst) [ "2026-03"; "2026-04" ] "one point per period ahead"
            Expect.floatClose { absolute = 1.0; relative = 0.0 } (float (snd points[0])) 35.0 "about 5 + 3 × 10"
            Expect.floatClose { absolute = 1.0; relative = 0.0 } (float (snd points[1])) 41.0 "about 5 + 3 × 12"

            Expect.stringContains record.Record.Points[0].Rendering "Forecast for 2026-03:" "its label and period"
            Expect.stringContains record.Record.Points[0].Rendering "fit sigma" "its uncertainty"
            Expect.isNone record.Record.Points[0].Interval "a model-backed forecast states no interval"

        testCase "each refusal fires by name"
        <| fun () ->
            let w, _, _ = seeded ()

            Expect.equal
                (compute w [ entry ] "other" 1 |> refusalOf)
                (ModelForecastRefusal.NotAllowlisted("other", [ lineName ]))
                "a line the allowlist does not name"

            Expect.equal
                (compute w [ entry ] lineName 4 |> refusalOf)
                (ModelForecastRefusal.HorizonOverCap(lineName, 4, 3))
                "a horizon over the line's cap"

            Expect.equal
                (compute w [ entry ] lineName 3 |> refusalOf)
                (ModelForecastRefusal.InputMissing("spend", "2026-05"))
                "an input with no fact for a period ahead"

            let unpromoted = { entry with Line = "empty" }

            Expect.equal
                (compute w [ unpromoted ] "empty" 1 |> refusalOf)
                (ModelForecastRefusal.LineRefused(ModelLineRefusal.UnknownLine "empty"))
                "a line nothing was ever promoted onto"

            Expect.stringContains
                (ModelForecastRefusal.describe (ModelForecastRefusal.NotAllowlisted("other", [ lineName ])))
                "model line 'other' is not allowlisted"
                "the wording names the line"

        testCase "an input the caller may not see is refused, naming the fact and never its value"
        <| fun () ->
            let w = world ()
            let artifact = approvedArtifact w 3.0 None |> Async.RunSynchronously
            promote w lineName artifact |> Async.RunSynchronously
            let hidden = spend w "2026-03" 10m Internal

            match compute w [ entry ] lineName 1 |> refusalOf with
            | ModelForecastRefusal.InputWithheld("spend", id, _) as refusal ->
                Expect.equal id hidden.FactId "the withheld fact"

                Expect.isFalse
                    ((ModelForecastRefusal.describe refusal).Contains "10")
                    "the wording never states the value"
            | other -> failtestf "must be withheld, got %A" other

        testCase "a vacant line, and a line whose artifact was retired outside it, are refused by name"
        <| fun () ->
            let w, artifact, _ = seeded ()

            w.Registry.TransitionStatus(
                w.Scope.ScopeId,
                artifact.CompositeKey.Hash,
                ModelArtifactStatus.Retired,
                Owner,
                UserId "owner-1"
            )
            |> Async.RunSynchronously
            |> ok
            |> ignore

            Expect.equal
                (compute w [ entry ] lineName 1 |> refusalOf)
                (ModelForecastRefusal.VacantLine(
                    lineName,
                    ModelLineVacancy.RetiredOutsideLine artifact.CompositeKey.Hash
                ))
                "retired outside the line"

            let w, artifact, _ = seeded ()

            ModelLines.retire (lineDeps w) w.Scope.ScopeId ModelTransitionAuthority.full {
                Line = lineName
                Author = ModelTransitionAuthor.LocalUser(UserId "owner-1", Owner)
                Reason = None
            }
            |> Async.RunSynchronously
            |> ok
            |> ignore

            match compute w [ entry ] lineName 1 |> refusalOf with
            | ModelForecastRefusal.VacantLine(line, ModelLineVacancy.Vacated key) as refusal ->
                Expect.equal (line, key) (lineName, artifact.CompositeKey.Hash) "vacated through the line"
                Expect.stringContains (ModelForecastRefusal.describe refusal) "is vacant" "said so"
            | other -> failtestf "must be vacant, got %A" other

        testCase "an input outside the declared support is refused, naming the input, the bound it crossed and the line"
        <| fun () ->
            let w, _, _ = seededWith [ 6m ]

            let below = compute w [ entry ] lineName 1 |> refusalOf

            Expect.equal
                below
                (ModelForecastRefusal.OutsideSupport(lineName, FitSupportBreach.BelowMinimum("spend", "6", "7")))
                "below the least spend the training vintage held"

            Expect.stringContains
                (ModelForecastRefusal.describe below)
                "model line 'demand' is not forecast outside its training: input 'spend' is 6, below the minimum 7"
                "the wording names the line, the input, its value and the bound"

            let w, _, _ = seededWith [ 15m ]

            Expect.equal
                (compute w [ entry ] lineName 1 |> refusalOf)
                (ModelForecastRefusal.OutsideSupport(lineName, FitSupportBreach.AboveMaximum("spend", "15", "14")))
                "above the greatest"

        testCase "an input on a bound is served"
        <| fun () ->
            let w, _, inputs = seededWith [ 7m; 14m ]
            let record = compute w [ entry ] lineName 2 |> ok

            Expect.equal record.Record.Inputs (inputs |> List.map _.FactId) "both inputs, each on a bound"

            Expect.equal
                record.Support
                [
                    {
                        Input = "spend"
                        Range = FitInputRange.Numeric(DatasetValue.Decimal "7", DatasetValue.Decimal "14")
                    }
                ]
                "the support it was served inside"

        testCase "a level the training vintage never held is refused by name; a held one is served"
        <| fun () ->
            let grouped = [
                Fit {
                    FitSpec.ols "units" [ "spend", Col "spend" ] with
                        GroupBy = [ "subject" ]
                }
            ]

            let w = world ()
            let elsewhere = fitOn w grouped (rows 3.0) |> Async.RunSynchronously
            let artifact = approvedFrom w elsewhere |> Async.RunSynchronously
            promote w lineName artifact |> Async.RunSynchronously
            w.Clock.Value <- t0.AddDays 1.0
            spend w "2026-03" 10m Surfaceable |> ignore
            let subject = Fact.subjectRendering acme

            Expect.equal
                (compute w [ entry ] lineName 1 |> refusalOf)
                (ModelForecastRefusal.OutsideSupport(lineName, FitSupportBreach.UnseenLevel("subject", subject)))
                "the subject reaches the score as a category, and this one was never trained"

            let here = fitOn w grouped (rowsOf subject 3.0) |> Async.RunSynchronously
            let artifact = approvedFrom w here |> Async.RunSynchronously
            promote w lineName artifact |> Async.RunSynchronously
            let record = compute w [ entry ] lineName 1 |> ok
            Expect.equal record.Artifact here.CompositeKey "served from the artifact trained on the subject"

        testCase "an artifact in the earlier format is refused as declaring no support, and a refit of the line serves"
        <| fun () ->
            let w = world ()
            let vintage = vintageOf w (rows 3.0) |> Async.RunSynchronously
            let current = fitOver w pipeline vintage |> Async.RunSynchronously

            let earlier =
                ComputeFitModelProviderTests.earlierFormatOf w.Artifacts w.Scope.ScopeId current
                |> Async.RunSynchronously

            let artifact = approvedFrom w earlier |> Async.RunSynchronously
            promote w lineName artifact |> Async.RunSynchronously
            w.Clock.Value <- t0.AddDays 1.0
            spend w "2026-03" 10m Surfaceable |> ignore

            let refusal = compute w [ entry ] lineName 1 |> refusalOf

            Expect.equal
                refusal
                (ModelForecastRefusal.NoSupport(lineName, earlier.CompositeKey.Hash))
                "an earlier-format artifact declares no support"

            Expect.stringContains (ModelForecastRefusal.describe refusal) "the line needs a refit" "said so"

            // The refit: the same pipeline over the same vintage, keyed under
            // the current provider version, so it is a new artifact.
            let refit = fitOver w pipeline vintage |> Async.RunSynchronously

            Expect.notEqual refit.CompositeKey.Hash earlier.CompositeKey.Hash "the refit is a new key"
            Expect.equal refit.CompositeKey.DatasetVersion earlier.CompositeKey.DatasetVersion "of the same vintage"
            let artifact = approvedFrom w refit |> Async.RunSynchronously
            promote w lineName artifact |> Async.RunSynchronously
            let record = compute w [ entry ] lineName 1 |> ok
            Expect.equal record.Artifact refit.CompositeKey "the refitted line serves"

        testCase "an external provider's artifact is refused even when approved and allowlisted"
        <| fun () ->
            let w, _, _ = seeded ()

            let external =
                approvedArtifact w 3.0 (Some "vendor.kernel") |> Async.RunSynchronously

            Expect.equal external.Status ModelArtifactStatus.Approved "approved"
            promote w "vendor" external |> Async.RunSynchronously
            let allowed = { entry with Line = "vendor" }

            Expect.equal
                (compute w [ allowed ] "vendor" 1 |> refusalOf)
                (ModelForecastRefusal.ExternalProvider(external.CompositeKey.Hash, "vendor.kernel"))
                "only a Compute-native artifact forecasts"
    ]

let gateTests =
    testList "the gate re-scores a model-backed forecast" [

        testCase "the gate's re-score equals the tool's bytes, and a stated point is admitted"
        <| fun () ->
            let w, _, _ = seeded ()
            let tool = compute w [ entry ] lineName 2 |> ok

            match rederive w [ entry ] FactToolResult tool.Record.Reference with
            | ModelForecastHolds again ->
                Expect.equal again.Record.Address tool.Record.Address "the same content address"
                Expect.equal again.Record.Points tool.Record.Points "the same points, byte for byte"
                Expect.equal again.Artifact tool.Artifact "the same artifact"
            | other -> failtestf "must hold, got %A" other

            let gate = gateOver w [ entry ]
            let point = tool.Record.Points[0]

            match checkAt w gate FactToolResult (stating point.Rendering tool.Record.Reference) with
            | Grounded _ -> ()
            | other -> failtestf "must be grounded, got %A" other

        testCase "a misquoted value is refused"
        <| fun () ->
            let w, _, _ = seeded ()
            let tool = compute w [ entry ] lineName 1 |> ok
            let gate = gateOver w [ entry ]

            match
                checkAt
                    w
                    gate
                    FactToolResult
                    (stating "Forecast for 2026-03: 99.0 (fit sigma 0.5)" tool.Record.Reference)
                |> reasonsOf
            with
            | [ MisstatedValue(reference, _, _) ] -> Expect.equal reference tool.Record.Reference "the reference"
            | other -> failtestf "must be misstated, got %A" other

        testCase "a published report refuses a model-backed forecast: it states no interval"
        <| fun () ->
            let w, _, _ = seeded ()
            let tool = compute w [ entry ] lineName 1 |> ok
            let gate = gateOver w [ entry ]

            Expect.equal
                (checkAt w gate FactNarrativePublication (stating tool.Record.Points[0].Rendering tool.Record.Reference)
                 |> reasonsOf)
                [ IncompleteForecast(tool.Record.Reference, [ "interval" ]) ]
                "chat and internal only"

        testCase "a retired artifact, and a line taken off the allowlist, are refused"
        <| fun () ->
            let w, artifact, _ = seeded ()
            let tool = compute w [ entry ] lineName 1 |> ok

            Expect.equal
                (rederive w [] FactToolResult tool.Record.Reference)
                (ModelForecastRefused(ModelForecastRefusal.NotAllowlisted(lineName, [])))
                "the allowlist moved"

            w.Registry.TransitionStatus(
                w.Scope.ScopeId,
                artifact.CompositeKey.Hash,
                ModelArtifactStatus.Retired,
                Owner,
                UserId "owner-1"
            )
            |> Async.RunSynchronously
            |> ok
            |> ignore

            match rederive w [ entry ] FactToolResult tool.Record.Reference with
            | ModelForecastRefused(ModelForecastRefusal.VacantLine(_, ModelLineVacancy.RetiredOutsideLine key)) ->
                Expect.equal key artifact.CompositeKey.Hash "the retired artifact"
            | other -> failtestf "must be refused, got %A" other

            let gate = gateOver w [ entry ]

            match checkAt w gate FactToolResult (stating tool.Record.Points[0].Rendering tool.Record.Reference) with
            | Grounded _ -> failtest "a retired model's forecast is never admitted"
            | _ -> ()

        testCase
            "the gate refuses an input outside the support, and an artifact that declares none, with the same cases"
        <| fun () ->
            let w, _, _ = seeded ()
            let tool = compute w [ entry ] lineName 1 |> ok
            w.Clock.Value <- t0.AddDays 2.0
            // The plan for March is revised past the training's greatest spend.
            spend w "2026-03" 20m Surfaceable |> ignore

            Expect.equal
                (rederive w [ entry ] FactToolResult tool.Record.Reference)
                (ModelForecastRefused(
                    ModelForecastRefusal.OutsideSupport(lineName, FitSupportBreach.AboveMaximum("spend", "20", "14"))
                ))
                "the re-score is refused as the tool would refuse it"

            let gate = gateOver w [ entry ]

            match checkAt w gate FactToolResult (stating tool.Record.Points[0].Rendering tool.Record.Reference) with
            | Grounded _ -> failtest "a forecast outside its model's support is never admitted"
            | _ -> ()

            let w, _, _ = seeded ()
            let tool = compute w [ entry ] lineName 1 |> ok
            w.Clock.Value <- t0.AddDays 2.0
            let current = fitOn w pipeline (rows 4.0) |> Async.RunSynchronously

            let earlier =
                ComputeFitModelProviderTests.earlierFormatOf w.Artifacts w.Scope.ScopeId current
                |> Async.RunSynchronously

            promote w lineName (approvedFrom w earlier |> Async.RunSynchronously)
            |> Async.RunSynchronously

            Expect.equal
                (rederive w [ entry ] FactToolResult tool.Record.Reference)
                (ModelForecastRefused(ModelForecastRefusal.NoSupport(lineName, earlier.CompositeKey.Hash)))
                "a line now naming an artifact that declares no support"

        testCase "a forecast from an artifact the line has since moved off is superseded, naming the line's current one"
        <| fun () ->
            let w, _, _ = seeded ()
            let tool = compute w [ entry ] lineName 1 |> ok
            w.Clock.Value <- t0.AddDays 2.0
            let next = approvedArtifact w 4.0 None |> Async.RunSynchronously
            promote w lineName next |> Async.RunSynchronously
            let now = compute w [ entry ] lineName 1 |> ok

            Expect.equal now.Artifact next.CompositeKey "the line names the next artifact"

            Expect.equal
                (rederive w [ entry ] FactToolResult tool.Record.Reference)
                (ModelForecastMoved(Some now.Record.Reference))
                "valid as known at its as-of, superseded now"

        testCase "the certificate names the line, the artifact's composite key and the as-of"
        <| fun () ->
            let w, artifact, inputs = seeded ()
            let tool = compute w [ entry ] lineName 1 |> ok
            let gate = gateOver w [ entry ]
            let document = stating tool.Record.Points[0].Rendering tool.Record.Reference

            let citations =
                match checkAt w gate FactToolResult document with
                | Grounded citations -> citations
                | other -> failtestf "must pass first, got %A" other

            let instructed = gate :?> IInstructedNarrativeGroundingGate

            match
                instructed.CertifyWith(
                    w.Scope,
                    "reader",
                    FactToolResult,
                    "narrative-model-fcst",
                    document,
                    GroundingCheckOptions.none,
                    citations
                )
                |> Async.RunSynchronously
            with
            | Error reason -> failtestf "the certificate must issue: %s" reason
            | Ok issued ->
                Expect.contains issued.CitedFactIds inputs[0].FactId "the chain reaches the input"

                let sealedCert =
                    JsonSerializer.Deserialize<GroundingCertificate>(issued.CertificateJson, PlatformJson.options)

                let admission =
                    match sealedCert.Body.Admissions with
                    | Some [ admission ] -> admission
                    | other -> failtestf "one admission must be sealed, got %A" other

                Expect.equal admission.Kind DeclaredForecast.AdmissionKind "Kind=forecast"

                let attribute name =
                    CertificateAdmission.attribute name admission |> Option.defaultValue []

                let k = artifact.CompositeKey

                Expect.equal (attribute CertificateAdmission.LineAttribute) [ lineName ] "the line"

                Expect.equal
                    (attribute CertificateAdmission.ArtifactAttribute)
                    [
                        k.Hash
                        k.SpecHash
                        k.DatasetVersion
                        string k.Seed
                        k.ProviderId
                        k.ProviderVersion
                    ]
                    "the artifact's composite key"

                Expect.equal
                    (attribute CertificateAdmission.AsOfAttribute)
                    [ Instant.toWire tool.Record.AsOf ]
                    "the as-of"

                Expect.equal (attribute CertificateAdmission.MethodAttribute) [ "modelLine" ] "its method"
                Expect.equal (attribute CertificateAdmission.InputsAttribute) [ inputs[0].FactId ] "its inputs"

                Expect.equal
                    (attribute CertificateAdmission.FitSigmaAttribute)
                    [ ForecastDeclaration.fixedText tool.Record.Declaration tool.Record.Error ]
                    "its fit sigma"

                Expect.equal
                    (attribute CertificateAdmission.SupportAttribute)
                    [ "spend=[7,14]" ]
                    "the support its inputs lay inside"
    ]

// ── A forecast over an input its surfaces withhold ────────────────────
//
// The planned spend is one supplier's data, restricted under a
// taint-propagating policy scoped to that supplier and permitted at no
// surface. A forecast from it is decided as a fact derived from it would be:
// a declared routine for the forecast's operation that the supplier accepted
// admits it, each crossing audited and budgeted; no routine, or a routine the
// supplier did not accept, refuses it exactly as before. The spend's values
// are chosen so that no other figure in any output contains them.

let private sealedPolicy = "supplier-terms"
let private supplier = "supplier-a"

/// The ref a forecast refused for the supplier's taint names: the one the
/// denial of a kept forecast of the same inputs names, the party that did not
/// accept.
let private refusedRef = DisclosureContributorScope.unsatisfiedRef [ supplier ]
let private sealedValues = [ 9.137m; 11.719m ]

let private sealedTerms (mode: DisclosureMode) : DisclosurePolicy = {
    PolicyRef = sealedPolicy
    Mode = mode
    PermitSurfaces = []
    ContributorScope = Some supplier
}

let private forecastRoutine (accepting: string list) : DeclassificationRoutine = {
    OperationId = NarrativeForecasts.FactOperationId
    Rationale = "a forecast states a projection of its inputs, never an input"
    AcceptingScopes = accepting
    Versions = []
}

let private oneCrossing: DeclassificationBudget = {
    OperationId = NarrativeForecasts.FactOperationId
    Charge = CountedCrossings 1
    NoiseMechanism = None
    Epoch = PerpetualBudget
    WithholdCharge = WithholdCharged
    ReservationTtl = TimeSpan.FromMinutes 15.0
}

/// A world whose gate composes `terms`, the routines `routines` and the
/// budgets `budgets`, with the artifact `trained` fits promoted onto the
/// line, a day before the clock now reads.
let private sealedWorldWith
    (terms: DisclosurePolicy)
    (routines: DeclassificationRoutine list)
    budgets
    (trained: World -> Async<ModelArtifact>)
    =
    let taint = DisclosureTaintConfig.ofLists [ terms ] routines

    let budgetsOf () =
        match budgets with
        | [] -> None
        | declared ->
            Some(
                DeclassificationBudgetConfig.create
                    (InMemoryPrivacyBudgetLedger(fun () -> DateTimeOffset t0) :> IPrivacyBudgetLedger)
                    declared
                |> DeclassificationBudgetConfig.withClock (fun () -> DateTimeOffset t0)
            )

    let w =
        worldWith (fun store events ->
            FactDisclosureGate.createConfiguredWithBudgets (Some taint) None (budgetsOf ()) store events)

    let artifact = trained w |> Async.RunSynchronously
    promote w lineName artifact |> Async.RunSynchronously
    w.Clock.Value <- t0.AddDays 1.0
    w

/// A world whose gate composes the supplier's policy under `mode`, the
/// routines `routines` and the budgets `budgets`, with the line promoted and
/// the planned spend for 2026-03 and 2026-04 asserted under the policy.
let private sealedWorld (mode: DisclosureMode) (routines: DeclassificationRoutine list) budgets =
    let w =
        sealedWorldWith (sealedTerms mode) routines budgets (fun w -> approvedArtifact w 3.0 None)

    let inputs =
        sealedValues
        |> List.mapi (fun k value -> spend w (sprintf "2026-%02d" (k + 3)) value (Restricted sealedPolicy))

    w, inputs

let private auditRows (w: World) (eventType: string) =
    w.Events.ReadBySource(w.Scope.ScopeId, FactEvents.SourceModule)
    |> Async.RunSynchronously
    |> List.filter (fun e -> e.EventType = eventType)

let private statesNoSealedValue (text: string) (what: string) =
    for value in sealedValues do
        Expect.isFalse (text.Contains(string value)) (sprintf "%s never states the input %M" what value)

let withheldTests =
    testList "a forecast over an input its surfaces withhold" [

        testCase "a routine the supplier accepted admits the forecast, audited per crossing and naming no input value"
        <| fun () ->
            let w, inputs = sealedWorld TaintPropagating [ forecastRoutine [ supplier ] ] []
            let tool = compute w [ entry ] lineName 2 |> ok

            Expect.equal
                tool.Record.Declassified
                [
                    for fact in inputs ->
                        {
                            FactId = fact.FactId
                            Metric = "spend"
                            Policies = [ sealedPolicy ]
                            Routine = NarrativeForecasts.FactOperationId
                            InputWithheld = true
                        }
                ]
                "each input names the policy cleared and the routine that cleared it"

            let declassified = auditRows w DisclosureEvents.DeclassifiedType

            Expect.equal declassified.Length 2 "one crossing at each surface the tool judged"

            for row in declassified do
                Expect.stringContains row.Payload tool.Record.Reference "the crossing names the forecast"
                Expect.stringContains row.Payload NarrativeForecasts.FactOperationId "and the routine"
                Expect.stringContains row.Payload supplier "and the party that accepted it"

            let accessed = auditRows w DisclosureEvents.AccessedType
            Expect.equal accessed.Length 2 "the supplier's data left at each surface, once"

            let denied = auditRows w DisclosureEvents.DeniedType

            Expect.isTrue
                (denied |> List.forall (fun row -> row.Payload.Contains sealedPolicy))
                "each input's own denial still names its policy"

            for row in declassified @ accessed @ denied do
                statesNoSealedValue row.Payload "an audit row"

            let answer =
                ModelForecasts.executeWith
                    (bound w [ entry ])
                    w.Store
                    w.Disclosure
                    w.Scope
                    "analyst"
                    """{"line":"demand","metric":"units","subject_hierarchy":"brand","subject_path":"acme","after":"2026-02","horizon":2}"""
                |> Async.RunSynchronously

            Expect.stringContains answer tool.Record.Reference "the tool answers with the forecast"
            statesNoSealedValue answer "the answer"

        testCase "no routine, or a routine the supplier did not accept, refuses as before"
        <| fun () ->
            for routines in [ []; [ forecastRoutine [ "supplier-b" ] ] ] do
                let w, inputs = sealedWorld TaintPropagating routines []

                match compute w [ entry ] lineName 1 |> refusalOf with
                | ModelForecastRefusal.InputWithheld("spend", id, policyRef) as refusal ->
                    Expect.equal id inputs[0].FactId "the withheld fact"
                    Expect.equal policyRef refusedRef "under the kept forecast's ref"

                    Expect.stringContains
                        (ModelForecastRefusal.describe refusal)
                        "a withheld input is never filled in"
                        "today's wording"

                    statesNoSealedValue (ModelForecastRefusal.describe refusal) "the refusal"
                | other -> failtestf "must be withheld, got %A" other

                Expect.isEmpty (auditRows w DisclosureEvents.DeclassifiedType) "nothing crossed"

        testCase "a routine narrowed to the line at its promotion admits; one narrowed to another promotion withholds"
        <| fun () ->
            let narrowedTo (versions: string list) = [
                {
                    forecastRoutine [ supplier ] with
                        Versions = versions
                }
            ]

            let w, _ = sealedWorld TaintPropagating (narrowedTo [ lineName + "@1" ]) []
            let tool = compute w [ entry ] lineName 1 |> ok

            Expect.equal
                (ForecastDeclaration.methodVersion tool.Record.Declaration)
                (lineName + "@1")
                "a model-backed forecast crosses at its line and promotion"

            for row in auditRows w DisclosureEvents.DeclassifiedType do
                Expect.stringContains row.Payload (lineName + "@1") "the audit names the version that crossed"

            let w, inputs = sealedWorld TaintPropagating (narrowedTo [ lineName + "@2" ]) []

            match compute w [ entry ] lineName 1 |> refusalOf with
            | ModelForecastRefusal.InputWithheld("spend", id, policyRef) ->
                Expect.equal id inputs[0].FactId "the withheld fact"
                Expect.equal policyRef refusedRef "under the kept forecast's ref"
            | other -> failtestf "a routine narrowed to another promotion must clear nothing, got %A" other

            Expect.isEmpty (auditRows w DisclosureEvents.DeclassifiedType) "nothing crossed"

        testCase "a Plain policy is refused even with a routine: a forecast keeps the stricter rule"
        <| fun () ->
            let w, _ = sealedWorld Plain [ forecastRoutine [ supplier ] ] []

            match compute w [ entry ] lineName 1 |> refusalOf with
            | ModelForecastRefusal.InputWithheld("spend", _, policyRef) ->
                Expect.equal policyRef sealedPolicy "under its own policy"
            | other -> failtestf "must be withheld, got %A" other

        testCase "a declassification budget that refuses is a refusal by name"
        <| fun () ->
            let w, inputs =
                sealedWorld TaintPropagating [ forecastRoutine [ supplier ] ] [ oneCrossing ]

            match compute w [ entry ] lineName 1 |> refusalOf with
            | ModelForecastRefusal.InputWithheld("spend", id, policyRef) ->
                Expect.equal id inputs[0].FactId "naming the input"

                Expect.equal
                    policyRef
                    (DeclassificationBudget.ExhaustedPrefix + NarrativeForecasts.FactOperationId)
                    "the budget, by name: the second surface found it spent"
            | other -> failtestf "must be refused by the budget, got %A" other

        testCase "the gate's re-score admits and withholds at each surface by that surface's own answer"
        <| fun () ->
            let w, _ = sealedWorld TaintPropagating [ forecastRoutine [ supplier ] ] []
            let tool = compute w [ entry ] lineName 1 |> ok

            for surface in [ FactToolResult; FactNarrativePublication ] do
                match rederive w [ entry ] surface tool.Record.Reference with
                | ModelForecastHolds again ->
                    Expect.equal again.Record.Address tool.Record.Address "the same forecast"
                    Expect.equal again.Record.Declassified tool.Record.Declassified "cleared as the tool cleared it"
                | other -> failtestf "must hold at %A, got %A" surface other

            // The same store, judged by a gate that declares no routine.
            let unrouted =
                FactDisclosureGate.createWithTaint
                    (DisclosureTaintConfig.ofLists [ sealedTerms TaintPropagating ] [])
                    w.Store
                    w.Events

            for surface in [ FactToolResult; FactNarrativePublication ] do
                Expect.equal
                    (ModelForecasts.rederive
                        (bound w [ entry ])
                        w.Store
                        unrouted
                        w.Scope
                        "reader"
                        surface
                        (tool.Record.Reference.Substring(DeclaredForecast.ReferenceKind.Length + 1))
                     |> Async.RunSynchronously)
                    (ModelForecastWithheld refusedRef)
                    "withheld where the surface's own answer withholds it"

            match
                checkAt
                    w
                    (gateOver w [ entry ])
                    FactToolResult
                    (stating tool.Record.Points[0].Rendering tool.Record.Reference)
            with
            | Grounded _ -> ()
            | other -> failtestf "must be grounded, got %A" other

        testCase "the certificate names the policies cleared and the routine, and no input value"
        <| fun () ->
            let w, inputs = sealedWorld TaintPropagating [ forecastRoutine [ supplier ] ] []
            let tool = compute w [ entry ] lineName 1 |> ok
            let gate = gateOver w [ entry ]
            let document = stating tool.Record.Points[0].Rendering tool.Record.Reference

            let citations =
                match checkAt w gate FactToolResult document with
                | Grounded citations -> citations
                | other -> failtestf "must pass first, got %A" other

            match
                (gate :?> IInstructedNarrativeGroundingGate)
                    .CertifyWith(
                        w.Scope,
                        "reader",
                        FactToolResult,
                        "narrative-model-fcst-sealed",
                        document,
                        GroundingCheckOptions.none,
                        citations
                    )
                |> Async.RunSynchronously
            with
            | Error reason -> failtestf "the certificate must issue: %s" reason
            | Ok issued ->
                let sealedCert =
                    JsonSerializer.Deserialize<GroundingCertificate>(issued.CertificateJson, PlatformJson.options)

                match sealedCert.Body.Admissions with
                | Some [ admission ] ->
                    Expect.equal
                        (CertificateAdmission.attribute CertificateAdmission.DeclassifiedAttribute admission)
                        (Some [
                            sprintf
                                "spend %s cleared %s by %s"
                                inputs[0].FactId
                                sealedPolicy
                                NarrativeForecasts.FactOperationId
                        ])
                        "the input, the policy cleared and the routine"
                | other -> failtestf "one admission must be sealed, got %A" other

                statesNoSealedValue issued.CertificateJson "the certificate"
    ]

// ── The support of an input its surface withholds ─────────────────────
//
// The support an artifact declares holds the least and greatest training
// value of each input, which for a withheld input are values of a series the
// surface may not disclose. Where the answering surface withholds the input
// and a routine admitted it, a refusal names the input and which way it lay
// outside, and the certificate states only that it lay inside, with the
// policy; an input the surface may show is stated as before. The outside
// values are chosen so that no other figure in any output contains them.

let private belowValue = 6.413m
let private aboveValue = 15.271m

/// The bounds of the spend the training vintage held.
let private spendBounds = [ "7"; "14" ]

/// The supplier's policy, taint-propagating, permitted in the conversation
/// and withheld at every surface that publishes beyond it.
let private conversationTerms: DisclosurePolicy = {
    sealedTerms TaintPropagating with
        PermitSurfaces = [ FactToolResult ]
}

/// A world under `terms` with the supplier's routine, the line promoted on
/// the spend-only artifact, and the planned spend for 2026-03 at `value`.
let private withheldSpendWorld (terms: DisclosurePolicy) (value: decimal) =
    let w =
        sealedWorldWith terms [ forecastRoutine [ supplier ] ] [] (fun w -> approvedArtifact w 3.0 None)

    w, spend w "2026-03" value (Restricted sealedPolicy)

let private withheldBreach (direction: FitSupportDirection) =
    ModelForecastRefusal.OutsideSupport(lineName, FitSupportBreach.Withheld("spend", direction, [ sealedPolicy ]))

let private statesNoBound (text: string) (value: decimal) (what: string) =
    Expect.isFalse (text.Contains(string value)) (sprintf "%s never states the input's value" what)

    for bound in spendBounds do
        Expect.isFalse (text.Contains bound) (sprintf "%s never states the bound %s" what bound)

/// A training vintage over a visible price beside the spend, price running
/// 3 to 8 out of step with the spend.
let private pricedSchema: DatasetSchema = {
    Columns = [
        column "subject" DatasetDType.Categorical DatasetColumnRole.PanelUnit
        column "period_from" DatasetDType.Timestamp DatasetColumnRole.PanelPeriod
        column "period_to" DatasetDType.Timestamp DatasetColumnRole.Plain
        column "spend" DatasetDType.Decimal DatasetColumnRole.Plain
        column "price" DatasetDType.Decimal DatasetColumnRole.Plain
        column "units" DatasetDType.Float DatasetColumnRole.Target
    ]
}

let private pricedArtifact (w: World) = async {
    let prices = [ 3; 5; 4; 6; 5; 7; 6; 8 ]

    let training = [
        for m in 1..8 ->
            let price = prices[m - 1]

            {
                Cells = [
                    DatasetValue.Categorical "north"
                    DatasetValue.Timestamp(month m)
                    DatasetValue.Timestamp(month (m + 1))
                    DatasetValue.Decimal(DatasetDecimal.tryParse (string (m + 6)) |> Option.get)
                    DatasetValue.Decimal(DatasetDecimal.tryParse (string price) |> Option.get)
                    DatasetValue.Float(
                        5.0
                        + 3.0 * float (m + 6)
                        + 2.0 * float price
                        + (if m % 2 = 0 then 0.5 else -0.5)
                    )
                ]
            }
    ]

    match! w.Datasets.Create(w.Scope.ScopeId, "priced-slice", pricedSchema, training, "u1", Map.empty, Versioned) with
    | Error e -> return failtestf "vintage failed: %s" (DatasetError.describe e)
    | Ok version ->
        let! outcome =
            fitOver w [ Fit(FitSpec.ols "units" [ "spend", Col "spend"; "price", Col "price" ]) ] {
                ScopeId = version.ScopeId
                DatasetId = version.DatasetId
                Version = version.Version
            }

        return! approvedFrom w outcome
}

let private pricedEntry = {
    entry with
        Inputs = [ "spend"; "price" ]
}

/// The price for `label`, visible everywhere.
let private price (w: World) (label: string) (value: decimal) : Fact =
    let draft: FactDraft = {
        Subject = acme
        Metric = MetricRef "price"
        Value = KernelFixtures.scalar value
        Period = monthPeriod label
        Method = HumanAsserted "planner"
        Evidence = {
            ResultRef = None
            InputHashes = []
            TriggerRef = None
        }
        Confidence = None
        Disclosure = Surfaceable
    }

    match w.Store.Assert(w.Scope, draft) |> Async.RunSynchronously with
    | Ok fact -> fact
    | Error e -> failtestf "assert failed: %s" (FactStoreError.describe e)

/// The support attribute of the certificate the gate issues at `surface`
/// over `record`'s first point.
let private supportCertifiedAt
    (w: World)
    (allow: ModelForecastLine list)
    (surface: FactEgressSurface)
    (record: ModelForecastRecord)
    =
    let gate = gateOver w allow
    let document = stating record.Record.Points[0].Rendering record.Record.Reference

    let citations =
        match checkAt w gate surface document with
        | Grounded citations -> citations
        | other -> failtestf "must pass first, got %A" other

    match
        (gate :?> IInstructedNarrativeGroundingGate)
            .CertifyWith(
                w.Scope,
                "reader",
                surface,
                "narrative-support",
                document,
                GroundingCheckOptions.none,
                citations
            )
        |> Async.RunSynchronously
    with
    | Error reason -> failtestf "the certificate must issue: %s" reason
    | Ok issued ->
        let sealedCert =
            JsonSerializer.Deserialize<GroundingCertificate>(issued.CertificateJson, PlatformJson.options)

        match sealedCert.Body.Admissions with
        | Some [ admission ] ->
            CertificateAdmission.attribute CertificateAdmission.SupportAttribute admission
            |> Option.defaultValue []
        | other -> failtestf "one admission must be sealed, got %A" other

let withheldSupportTests =
    testList "the support of an input its surface withholds" [

        testCase "a withheld input below or above its support is refused naming the line, the input and the direction"
        <| fun () ->
            for value, direction, words in
                [
                    belowValue, FitSupportDirection.Below, "below the least value"
                    aboveValue, FitSupportDirection.Above, "above the greatest value"
                ] do
                let w, _ = withheldSpendWorld (sealedTerms TaintPropagating) value
                let refusal = compute w [ entry ] lineName 1 |> refusalOf

                Expect.equal refusal (withheldBreach direction) "the input, the direction and the policy"
                let text = ModelForecastRefusal.describe refusal

                Expect.stringContains
                    text
                    (sprintf
                        "model line 'demand' is not forecast outside its training: input 'spend' is %s its training vintage held; it is withheld here under %s"
                        words
                        sealedPolicy)
                    "the wording names the line, the input, the direction and the policy"

                statesNoBound text value "the refusal"

        testCase "the check is unchanged: an input on its bound is served and one past it is never extrapolated"
        <| fun () ->
            let w, _ = withheldSpendWorld (sealedTerms TaintPropagating) 14m
            let record = compute w [ entry ] lineName 1 |> ok
            Expect.isNonEmpty record.Record.Declassified "served on its bound, admitted through the routine"

            let w, _ = withheldSpendWorld (sealedTerms TaintPropagating) 14.001m

            Expect.equal
                (compute w [ entry ] lineName 1 |> refusalOf)
                (withheldBreach FitSupportDirection.Above)
                "a thousandth past it is refused, the bound unstated"

        testCase "the gate's re-score words the breach as the surface it is asked about may state it"
        <| fun () ->
            for terms, conversation in
                [
                    sealedTerms TaintPropagating, withheldBreach FitSupportDirection.Above
                    conversationTerms,
                    ModelForecastRefusal.OutsideSupport(
                        lineName,
                        FitSupportBreach.AboveMaximum("spend", string aboveValue, "14")
                    )
                ] do
                let w, _ = withheldSpendWorld terms 10m
                let tool = compute w [ entry ] lineName 1 |> ok
                w.Clock.Value <- t0.AddDays 2.0
                // The plan for March is revised past the training's greatest spend.
                spend w "2026-03" aboveValue (Restricted sealedPolicy) |> ignore

                Expect.equal
                    (rederive w [ entry ] FactToolResult tool.Record.Reference)
                    (ModelForecastRefused conversation)
                    "in the conversation, as the conversation may state it"

                match rederive w [ entry ] FactNarrativePublication tool.Record.Reference with
                | ModelForecastRefused refusal ->
                    Expect.equal refusal (withheldBreach FitSupportDirection.Above) "withheld where it publishes"
                    statesNoBound (ModelForecastRefusal.describe refusal) aboveValue "the published refusal"
                | other -> failtestf "must be refused, got %A" other

        testCase "an input the conversation may see is refused there with its bound, as the tool answers it"
        <| fun () ->
            let w, _ = withheldSpendWorld conversationTerms belowValue

            Expect.equal
                (compute w [ entry ] lineName 1 |> refusalOf)
                (ModelForecastRefusal.OutsideSupport(
                    lineName,
                    FitSupportBreach.BelowMinimum("spend", string belowValue, "7")
                ))
                "the conversation's own answer states the bound"

        testCase
            "the certificate states no range for a withheld input and names its policy; a visible input keeps its range"
        <| fun () ->
            let w =
                sealedWorldWith (sealedTerms TaintPropagating) [ forecastRoutine [ supplier ] ] [] pricedArtifact

            spend w "2026-03" sealedValues[0] (Restricted sealedPolicy) |> ignore
            price w "2026-03" 5m |> ignore
            let tool = compute w [ pricedEntry ] lineName 1 |> ok

            Expect.equal
                (supportCertifiedAt w [ pricedEntry ] FactToolResult tool)
                [ sprintf "spend=inside (withheld under %s)" sealedPolicy; "price=[3,8]" ]
                "the withheld spend states it lay inside and its policy, the visible price its range"

        testCase "the certificate where the input is visible keeps its range"
        <| fun () ->
            let w, _ = withheldSpendWorld conversationTerms 10m
            let tool = compute w [ entry ] lineName 1 |> ok

            Expect.equal
                (supportCertifiedAt w [ entry ] FactToolResult tool)
                [ "spend=[7,14]" ]
                "the conversation may see the spend, so its certificate states the range"

        testCase "every direction, a level never trained included, is redacted alike and states no value"
        <| fun () ->
            let declassified: DeclassifiedInput list = [
                {
                    FactId = "f1"
                    Metric = "region"
                    Policies = [ "terms-b"; sealedPolicy ]
                    Routine = NarrativeForecasts.FactOperationId
                    InputWithheld = true
                }
            ]

            for breach, direction in
                [
                    FitSupportBreach.BelowMinimum("region", "61", "73"), FitSupportDirection.Below
                    FitSupportBreach.AboveMaximum("region", "97", "83"), FitSupportDirection.Above
                    FitSupportBreach.UnseenLevel("region", "south-east"), FitSupportDirection.UnseenLevel
                    FitSupportBreach.Incomparable("region", "59"), FitSupportDirection.Incomparable
                ] do
                let redacted = FitSupport.redact declassified breach

                Expect.equal
                    redacted
                    (FitSupportBreach.Withheld("region", direction, [ sealedPolicy; "terms-b" ]))
                    "the input, the direction and the policies, sorted"

                let text = FitSupport.describe redacted

                for leaked in [ "61"; "73"; "97"; "83"; "south-east"; "59" ] do
                    Expect.isFalse (text.Contains leaked) (sprintf "no value and no bound: %s" text)

                Expect.equal (FitSupport.redact [] breach) breach "an input the surface may show is unchanged"
                Expect.equal (FitSupport.redact declassified redacted) redacted "redacting twice changes nothing"

            Expect.equal
                (FitSupport.statement declassified {
                    Input = "region"
                    Range = FitInputRange.Levels [ "north"; "south" ]
                })
                (sprintf "region=inside (withheld under %s+terms-b)" sealedPolicy)
                "a withheld input's levels are not stated"

            Expect.equal
                (FitSupport.statement declassified {
                    Input = "spend"
                    Range = FitInputRange.Levels [ "north"; "south" ]
                })
                "spend={north,south}"
                "another input's levels are"
    ]

// ── A forecast over an input its surfaces permit ──────────────────────
//
// The supplier's policy permits the spend at both surfaces the tool judges,
// and taints whatever is derived from it. The forecast inherits that: it is
// admitted only through a routine for the forecast operation the supplier
// accepted, as a fact computed from the spend would be.

let private permittedTerms: DisclosurePolicy = {
    sealedTerms TaintPropagating with
        PermitSurfaces = [ FactToolResult; FactNarrativePublication ]
}

let private twoCrossings: DeclassificationBudget = {
    oneCrossing with
        Charge = CountedCrossings 2
}

let private permittedWorld (terms: DisclosurePolicy) (routines: DeclassificationRoutine list) budgets =
    let w =
        sealedWorldWith terms routines budgets (fun w -> approvedArtifact w 3.0 None)

    let inputs =
        sealedValues
        |> List.mapi (fun k value -> spend w (sprintf "2026-%02d" (k + 3)) value (Restricted sealedPolicy))

    w, inputs

let permittedTests =
    testList "a forecast over an input its surfaces permit" [

        testCase "with no routine, or one the supplier did not accept, it refuses naming the policy and no value"
        <| fun () ->
            for routines in [ []; [ forecastRoutine [ "supplier-b" ] ] ] do
                let w, inputs = permittedWorld permittedTerms routines []

                match compute w [ entry ] lineName 1 |> refusalOf with
                | ModelForecastRefusal.InputWithheld("spend", id, policyRef) as refusal ->
                    Expect.equal id inputs[0].FactId "the input the forecast would inherit from"
                    Expect.equal policyRef refusedRef "under the kept forecast's ref"
                    statesNoSealedValue (ModelForecastRefusal.describe refusal) "the refusal"
                | other -> failtestf "must refuse, got %A" other

                Expect.isEmpty (auditRows w DisclosureEvents.DeclassifiedType) "nothing crossed"
                let denied = auditRows w DisclosureEvents.DeniedType
                Expect.isNonEmpty denied "the refusal is audited, as the kept forecast's denial is"

                for row in denied do
                    Expect.stringContains
                        row.Payload
                        ("\"FactId\":\""
                         + DisclosureStages.refusedFigure NarrativeForecasts.FactOperationId "")
                        "naming the refused forecast, never an input: each is shown itself"

                    Expect.stringContains row.Payload refusedRef "and the kept forecast's ref"

        testCase "with the supplier's routine it is admitted, one crossing per surface, each charged to the budget"
        <| fun () ->
            let w, inputs =
                permittedWorld permittedTerms [ forecastRoutine [ supplier ] ] [ twoCrossings ]

            let tool = compute w [ entry ] lineName 2 |> ok

            Expect.equal
                (tool.Record.Declassified
                 |> List.map (fun i -> i.FactId, i.Policies, i.InputWithheld))
                [ for fact in inputs -> fact.FactId, [ sealedPolicy ], false ]
                "each input cleared for the forecast, and shown itself"

            let declassified = auditRows w DisclosureEvents.DeclassifiedType
            Expect.equal declassified.Length 2 "one crossing at each surface the tool judged"

            for row in declassified do
                Expect.stringContains row.Payload tool.Record.Reference "the crossing names the forecast"
                Expect.stringContains row.Payload supplier "and the party that accepted it"

            for row in declassified @ auditRows w DisclosureEvents.AccessedType do
                statesNoSealedValue row.Payload "an audit row"

            match compute w [ entry ] lineName 2 |> refusalOf with
            | ModelForecastRefusal.InputWithheld("spend", _, policyRef) ->
                Expect.equal
                    policyRef
                    (DeclassificationBudget.ExhaustedPrefix + NarrativeForecasts.FactOperationId)
                    "the two crossings were charged, so a second forecast finds the budget spent"
            | other -> failtestf "must be refused by the budget, got %A" other

        testCase "a routine narrowed to another promotion withholds"
        <| fun () ->
            let w, inputs =
                permittedWorld permittedTerms [
                    {
                        forecastRoutine [ supplier ] with
                            Versions = [ lineName + "@2" ]
                    }
                ] []

            match compute w [ entry ] lineName 1 |> refusalOf with
            | ModelForecastRefusal.InputWithheld("spend", id, policyRef) ->
                Expect.equal (id, policyRef) (inputs[0].FactId, refusedRef) "under the kept forecast's ref"
            | other -> failtestf "must refuse, got %A" other

        testCase "the gate's re-score admits with the routine and withholds without it"
        <| fun () ->
            let w, _ = permittedWorld permittedTerms [ forecastRoutine [ supplier ] ] []
            let tool = compute w [ entry ] lineName 1 |> ok

            let unrouted =
                FactDisclosureGate.createWithTaint
                    (DisclosureTaintConfig.ofLists [ permittedTerms ] [])
                    w.Store
                    w.Events

            for surface in [ FactToolResult; FactNarrativePublication ] do
                match rederive w [ entry ] surface tool.Record.Reference with
                | ModelForecastHolds again ->
                    Expect.equal again.Record.Declassified tool.Record.Declassified "cleared as the tool cleared it"
                | other -> failtestf "must hold at %A, got %A" surface other

                Expect.equal
                    (ModelForecasts.rederive
                        (bound w [ entry ])
                        w.Store
                        unrouted
                        w.Scope
                        "reader"
                        surface
                        (tool.Record.Reference.Substring(DeclaredForecast.ReferenceKind.Length + 1))
                     |> Async.RunSynchronously)
                    (ModelForecastWithheld refusedRef)
                    (sprintf "withheld at %A with no routine" surface)

            match
                checkAt
                    w
                    (gateOver w [ entry ])
                    FactToolResult
                    (stating tool.Record.Points[0].Rendering tool.Record.Reference)
            with
            | Grounded _ -> ()
            | other -> failtestf "must be grounded, got %A" other

        testCase "a Plain policy permitted at the surfaces decides as before: admitted, crossing nothing"
        <| fun () ->
            let w, _ =
                permittedWorld { permittedTerms with Mode = Plain } [ forecastRoutine [ supplier ] ] []

            let tool = compute w [ entry ] lineName 1 |> ok
            Expect.isEmpty tool.Record.Declassified "nothing to clear"
            Expect.isEmpty (auditRows w DisclosureEvents.DeclassifiedType) "and nothing crossed"
    ]

let composeTests =
    testList "the allowlist on FactsComposeOptions" [

        testCase "no allowlist, or an empty one, declares no tool: default deny"
        <| fun () ->
            let declared (allow: ModelForecastLine list) : ModelForecastsDeclaration = {
                Allow = allow
                Deps = fun _ -> failtest "the substrate is built only when the gate or the tool is resolved"
            }

            let toolsOf (models: ModelForecastsDeclaration option) =
                ServerApp.empty
                |> FactsCompose.withOptions {
                    FactsComposeOptions.defaults with
                        EnableStore = true
                        ModelForecasts = models
                }
                |> _.AITools
                |> List.map (fst >> _.Name)

            Expect.isFalse (toolsOf None |> List.contains ModelForecasts.ToolName) "absent: no tool"
            Expect.isFalse (toolsOf (Some(declared [])) |> List.contains ModelForecasts.ToolName) "empty: no tool"

            Expect.isTrue
                (toolsOf (Some(declared [ entry ])) |> List.contains ModelForecasts.ToolName)
                "an allowed line: the tool"

        testCase "a malformed allowlist is refused, naming the field"
        <| fun () ->
            let refusalsOf (allow: ModelForecastLine list) =
                FactsComposeOptions.refusals {
                    FactsComposeOptions.defaults with
                        ModelForecasts =
                            Some {
                                Allow = allow
                                Deps = fun _ -> failtest "not built"
                            }
                }

            for allow in
                [
                    [ entry; entry ]
                    [ { entry with Line = "a:b" } ]
                    [ { entry with Inputs = [ "subject" ] } ]
                ] do
                Expect.exists
                    (refusalsOf allow)
                    (function
                    | CompositionRefusal.InvalidDeclaration("FactsComposeOptions.ModelForecasts", _) -> true
                    | _ -> false)
                    "named by its field"

            Expect.isEmpty (refusalsOf [ entry ]) "a well-formed allowlist composes"
    ]

let tests =
    testList "Forecast with model" [
        toolTests
        gateTests
        withheldTests
        withheldSupportTests
        permittedTests
        composeTests
    ]