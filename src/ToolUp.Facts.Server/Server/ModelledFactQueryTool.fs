// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

namespace ToolUp.Facts

open System
open Fuaran.Facts
open Microsoft.AspNetCore.Http
open ToolUp.Facts
open ToolUp.Platform
open ToolUp.Platform.Compose
open ToolUp.Platform.Scope
open ToolUp.Platform.VectorKnowledgeTypes

// ─── The assistant's modelled-fact tools ─────────────────────────────
//
// Two ServerResident AI tools over `IModelledFactStore`, and over nothing
// else: `query_modelled_facts` answers a metric's published model outputs,
// and `list_modelled_fact_models` lists the models that published them. They
// are siblings of `query_facts` and never stand in for it. `query_facts` reads
// observed Facts from `IFactStore`; these read `ModelledFact` records, which
// that store never holds, and neither tool is handed an `IFactStore`. So a
// turn that asked both kinds of question holds the answers apart: an observed
// figure under `facts` with its `factId`, a modelled one under
// `modelledFacts` with its `mfact:` reference, the model's provenance and its
// run mode.
//
// **Disclosure at the door.** Every record either tool reads passes the fact
// tier's disclosure gate at the `FactToolResult` surface, judged by its own
// classification (`ModelledFactDisclosure.check`, the judgement a narrative's
// `mfact:` citation gets). A withheld record is answered as its id, the
// restricting policy and the canonical refusal wording, never its value or
// its reference; the listing counts withheld records and names no metric
// only they carry. An id the gate returns no verdict for is withheld.
//
// Scope isolation is structural (GP 4): the executor forwards the caller's
// resolved storage scope to the store and to the gate.
//
// **Registration (GP 11, GP 13).** `FactsCompose.withModelledFactTools`
// declares both tools on `ServerApp.AITools`; nothing else does. They arm
// where the AI companion composes, and read the modelled fact store and the
// fact tier's disclosure gate from the request's services: without either,
// each answers its named refusal.
//
// **The answer gate checks what they return.** The same builder registers the
// `mfact:` reference kind (`citationKind`), so a modelled figure the assistant
// states is verified against the record its reference names, re-read in the
// turn's scope through the same disclosure judgement; a withheld record
// verifies nothing. Without the builder no kind is registered and the gate
// treats a modelled figure as it did before: unverified.

/// The assistant's tools over published model outputs: `query_modelled_facts`
/// and `list_modelled_fact_models`. Declared by
/// `FactsCompose.withModelledFactTools`; consumers normally never call this
/// module directly.
[<RequireQualifiedAccess>]
module ModelledFactQueryTool =

    /// The name of the tool that answers a metric's published model outputs.
    [<Literal>]
    let QueryName = "query_modelled_facts"

    /// The name of the tool that lists the models that published outputs.
    [<Literal>]
    let ListName = "list_modelled_fact_models"

    let private runModeCases =
        ModelRunMode.all |> List.map (fun mode -> ModelRunMode.code mode, Some mode)

    let private runModeDescription =
        "Optional — restrict to one run mode: "
        + (ModelRunMode.all |> List.map ModelRunMode.code |> String.concat ", ")
        + ". promoted and frozen are approved outputs (frozen is a stored fit's estimate); extendedPreview and refitPreview are previews."

    /// The `query_modelled_facts` declaration: a read of published model
    /// outputs, declared `ReadFacts` so the assistant's answer gate reads its
    /// result as figures.
    let queryDefinition: AIToolDefinition = {
        Name = QueryName
        Description =
            "Query the deployment's published model outputs for a metric — estimates a statistical or analytical model produced, never observed data. Use query_facts for observed figures; this tool never returns them, and an observed figure is never returned here. Each record carries its reference (cite it exactly, written mfact:<id>), the canonical rendering of its value (quote it exactly — do not recompute or reformat), the subject and period it describes, the model's provenance (model id, version, specification and dataset-vintage hashes, provider), its run mode (frozen, extendedPreview, refitPreview or promoted — say so when a figure is a preview), and its statistical uncertainty when the model stated one. Always tell the user a figure is modelled, and by which model. Records that exist but are restricted come back in a separate `withheld` list naming the restricting policy — you may say such a figure exists and why it is withheld, but you never receive it. Model ids and metrics come from list_modelled_fact_models. Results are scoped to the current user/team."
        Parameters = [
            {
                Name = "metric"
                Type = "string"
                Description = "Registered metric id the model outputs are about (e.g. \"revenue\")."
                Required = true
                Default = None
            }
            {
                Name = "subject_hierarchy"
                Type = "string"
                Description =
                    "Optional — stable id of the subject hierarchy (e.g. \"brand\"). Omit for every subject the model published for."
                Required = false
                Default = None
            }
            {
                Name = "subject_path"
                Type = "string"
                Description =
                    "Optional — the subject instance as ordered member ids from the hierarchy root, separated by \">\" (e.g. \"acme>widget-x\"). Needs subject_hierarchy; with the hierarchy and no path, the hierarchy-root roll-up."
                Required = false
                Default = None
            }
            {
                Name = "model_id"
                Type = "string"
                Description = "Optional — restrict to one model."
                Required = false
                Default = None
            }
            {
                Name = "model_version"
                Type = "string"
                Description = "Optional — restrict to one version (vintage) of the model's fit."
                Required = false
                Default = None
            }
            {
                Name = "run_mode"
                Type = "string"
                Description = runModeDescription
                Required = false
                Default = None
            }
            {
                Name = "period_from"
                Type = "string"
                Description =
                    "Optional ISO-8601 UTC instant — restrict to records whose period overlaps [period_from, period_to). Either bound may be given alone."
                Required = false
                Default = None
            }
            {
                Name = "period_to"
                Type = "string"
                Description = "Optional ISO-8601 UTC instant — the exclusive upper bound of the period window."
                Required = false
                Default = None
            }
            {
                Name = "as_of"
                Type = "string"
                Description =
                    "Optional ISO-8601 UTC instant — only records the model produced at or before it. Omit for every record."
                Required = false
                Default = None
            }
        ]
        SourceModule = ModelledFactEvents.SourceModule
        EmitsActions = None
        Location = ServerResident
        Surface = Both
        IsLiveInterface = false
        ResultBudget = DefaultResultBudget
        Effects = ToolEffectDeclaration.readFacts
    }

    /// The `list_modelled_fact_models` declaration: the discovery surface the
    /// query's model ids and metrics come from.
    let listDefinition: AIToolDefinition = {
        Name = ListName
        Description =
            "List the models whose outputs the deployment has published: per model version and run mode, its provider, its specification and dataset-vintage hashes, the metrics it published, how many records you may read, how many are withheld, and when its latest output was produced. Use the model ids and metrics with query_modelled_facts. These are model outputs, never observed data. Results are scoped to the current user/team."
        Parameters = [
            {
                Name = "metric"
                Type = "string"
                Description = "Optional — only models that published this metric."
                Required = false
                Default = None
            }
            {
                Name = "run_mode"
                Type = "string"
                Description = runModeDescription
                Required = false
                Default = None
            }
        ]
        SourceModule = ModelledFactEvents.SourceModule
        EmitsActions = None
        Location = ServerResident
        Surface = Both
        IsLiveInterface = false
        ResultBudget = DefaultResultBudget
        Effects = ToolEffectDeclaration.readFacts
    }

    // ── Arguments ─────────────────────────────────────────────────

    let private optionalString root name =
        FactTool.stringArg root name
        |> Result.map (Option.filter (String.IsNullOrWhiteSpace >> not))

    let private parseQuery (argsJson: string) : Result<ModelledFactQuery, string> =
        let hint = "Metric ids and model ids come from list_modelled_fact_models."

        let parsed =
            FactTool.parseObject argsJson
            |> Result.bind (fun root ->
                FactTool.requiredArg hint root "metric"
                |> Result.bind (fun metric ->
                    optionalString root "subject_hierarchy"
                    |> Result.bind (fun hierarchy ->
                        optionalString root "subject_path"
                        |> Result.bind (fun path ->
                            match hierarchy, path with
                            | None, Some _ -> Error "Argument 'subject_path' needs 'subject_hierarchy'."
                            | _ ->
                                optionalString root "model_id"
                                |> Result.bind (fun modelId ->
                                    optionalString root "model_version"
                                    |> Result.bind (fun modelVersion ->
                                        FactTool.enumArg root "run_mode" runModeCases None
                                        |> Result.bind (fun runMode ->
                                            FactTool.periodArg root
                                            |> Result.bind (fun period ->
                                                FactTool.instantArg root "as_of"
                                                |> Result.map (fun asOf -> {
                                                    ModelledFactQuery.all with
                                                        Subject =
                                                            hierarchy
                                                            |> Option.map (fun h -> {
                                                                Hierarchy = h
                                                                Path =
                                                                    path
                                                                    |> Option.map FactTool.pathSegments
                                                                    |> Option.defaultValue []
                                                            })
                                                        Metric = Some(MetricRef metric)
                                                        PeriodOverlaps = period
                                                        ModelId = modelId
                                                        ModelVersion = modelVersion
                                                        RunMode = runMode
                                                        AsOf = asOf
                                                })))))))))

        parsed

    let private parseList (argsJson: string) : Result<ModelledFactQuery, string> =
        FactTool.parseObject argsJson
        |> Result.bind (fun root ->
            optionalString root "metric"
            |> Result.bind (fun metric ->
                FactTool.enumArg root "run_mode" runModeCases None
                |> Result.map (fun runMode -> {
                    ModelledFactQuery.all with
                        Metric = metric |> Option.map MetricRef
                        RunMode = runMode
                })))

    // ── Projection ────────────────────────────────────────────────

    let private iso (instant: Instant) =
        (Instant.toDateTime instant).ToString "o"

    let private provenance (model: ModelProvenance) = {|
        modelId = model.ModelId
        modelVersion = model.ModelVersion
        specHash = model.SpecHash
        datasetVintageHash = model.DatasetVintageHash
        provider = model.ProviderId
        runMode = ModelRunMode.code model.RunMode
    |}

    let private uncertainty (u: ModelUncertainty) = {|
        method = u.Method
        standardError = u.StandardError |> Option.map _.Text
        lower = u.Lower |> Option.map _.Text
        upper = u.Upper |> Option.map _.Text
        confidenceLevel = u.ConfidenceLevel |> Option.map _.Text
        distribution =
            u.DistributionSummary
            |> Option.map (
                Map.toList
                >> List.map (fun (name, value) -> {| name = name; value = value.Text |})
            )
    |}

    /// Judge `facts` for `principal` at the tool-result surface, and split
    /// them into the disclosable records and the withheld ones, each withheld
    /// one with the policy that restricts it.
    let private judge
        (gate: IFactDisclosureGate)
        (scope: ResolvedScope)
        (principal: string)
        (facts: ModelledFact list)
        : Async<ModelledFact list * (ModelledFact * string) list> =
        async {
            let! verdicts = ModelledFactDisclosure.check gate scope principal FactToolResult facts
            let verdictFor = FactDisclosureGate.verdictFor verdicts

            let disclosable, withheld =
                facts
                |> List.map (fun fact -> fact, verdictFor fact.ModelledFactId)
                |> List.partition (fun (_, verdict) -> verdict = FactDisclosable)

            return
                disclosable |> List.map fst,
                withheld
                |> List.map (fun (fact, verdict) ->
                    match verdict with
                    | FactNotDisclosable policyRef -> fact, policyRef
                    | FactDisclosable -> fact, "unknown-fact")
        }

    // ── Execution ─────────────────────────────────────────────────

    /// `query_modelled_facts` over explicit dependencies: `store` is read
    /// under `scope`, every record judged by `gate` for `principal`, and each
    /// disclosable one rendered under `registry`'s declaration of its metric
    /// (`None` renders verbatim). No `IFactStore` is read.
    let queryWith
        (store: IModelledFactStore)
        (gate: IFactDisclosureGate)
        (registry: Grounding.IMetricRegistry option)
        (scope: ResolvedScope)
        (principal: string)
        (argsJson: string)
        : Async<string> =
        async {
            match parseQuery argsJson with
            | Error message -> return FactTool.serialize {| error = message |}
            | Ok query ->
                match! store.Query(scope, query) with
                | Error fault ->
                    return
                        FactTool.serialize {|
                            error = FactStoreError.describe fault
                        |}
                | Ok facts ->
                    let! disclosable, withheld = judge gate scope principal facts

                    let metricDef =
                        query.Metric
                        |> Option.bind (fun m -> registry |> Option.bind (fun r -> r.TryGetMetric m.Value))

                    return
                        FactTool.serialize {|
                            modelledFacts =
                                disclosable
                                |> List.map (fun fact -> {|
                                    reference = ModelledFactCitation.reference fact
                                    modelledFactId = fact.ModelledFactId
                                    subject = Fact.subjectRendering fact.Subject
                                    metric = fact.Metric.Value
                                    rendering = FactRendering.renderFor metricDef fact.Value
                                    periodFrom = iso fact.Period.From
                                    periodTo = iso fact.Period.To
                                    periodLabel = fact.Period.Label
                                    asOf = iso fact.AsOf
                                    model = provenance fact.Model
                                    uncertainty = fact.Uncertainty |> Option.map uncertainty
                                    inputs = fact.Evidence.InputHashes
                                |})
                            withheld =
                                withheld
                                |> List.map (fun (fact, policyRef) -> {|
                                    modelledFactId = fact.ModelledFactId
                                    policyRef = policyRef
                                    status = FactDisclosureVerdict.refusalText policyRef
                                |})
                        |}
        }

    /// `list_modelled_fact_models` over explicit dependencies: every record in
    /// `scope` the arguments admit, grouped by model, version and run mode,
    /// each counted as readable or withheld by `gate` for `principal`. Only a
    /// readable record names a metric.
    let listWith
        (store: IModelledFactStore)
        (gate: IFactDisclosureGate)
        (scope: ResolvedScope)
        (principal: string)
        (argsJson: string)
        : Async<string> =
        async {
            match parseList argsJson with
            | Error message -> return FactTool.serialize {| error = message |}
            | Ok query ->
                match! store.Query(scope, query) with
                | Error fault ->
                    return
                        FactTool.serialize {|
                            error = FactStoreError.describe fault
                        |}
                | Ok facts ->
                    let! disclosable, withheld = judge gate scope principal facts
                    let readable = disclosable |> List.map _.ModelledFactId |> Set.ofList
                    let withheldIds = withheld |> List.map (fst >> _.ModelledFactId) |> Set.ofList

                    let models =
                        facts
                        |> List.groupBy _.Model
                        |> List.sortBy (fun (model, _) ->
                            struct (model.ModelId, model.ModelVersion, ModelRunMode.code model.RunMode))
                        |> List.map (fun (model, records) ->
                            let shown = records |> List.filter (fun f -> readable.Contains f.ModelledFactId)

                            {|
                                model = provenance model
                                metrics = shown |> List.map _.Metric.Value |> List.distinct |> List.sort
                                records = shown.Length
                                withheld =
                                    records
                                    |> List.filter (fun f -> withheldIds.Contains f.ModelledFactId)
                                    |> List.length
                                latestAsOf =
                                    match shown with
                                    | [] -> None
                                    | _ -> Some(shown |> List.maxBy _.AsOf.Ticks |> (fun f -> iso f.AsOf))
                            |})

                    return FactTool.serialize {| models = models |}
        }

    // ── HttpContext adapters ──────────────────────────────────────

    let private define
        (name: string)
        (run:
            IModelledFactStore
                -> IFactDisclosureGate
                -> Grounding.IMetricRegistry option
                -> ResolvedScope
                -> string
                -> string
                -> Async<string>)
        : HttpContext -> string -> Async<string> =
        fun ctx argsJson ->
            let services = ctx.RequestServices

            match
                ServiceComposition.tryService<IModelledFactStore> services,
                ServiceComposition.tryService<IFactDisclosureGate> services
            with
            | Some store, Some gate ->
                run
                    store
                    gate
                    (ServiceComposition.tryService<Grounding.IMetricRegistry> services)
                    (StorageScopeResolver.ScopeResolution.forRequest ctx)
                    (FactTool.userIdOf ctx)
                    argsJson
            | None, _ -> async {
                return
                    FactTool.serialize {|
                        error = $"No modelled fact store is composed in this deployment — `{name}` is unavailable."
                    |}
              }
            | Some _, None -> async {
                return
                    FactTool.serialize {|
                        error =
                            $"The fact tier's disclosure gate is not composed in this deployment — `{name}` is unavailable."
                    |}
              }

    /// The registered `query_modelled_facts` executor.
    let executeQuery: HttpContext -> string -> Async<string> =
        define QueryName queryWith

    /// The registered `list_modelled_fact_models` executor.
    let executeList: HttpContext -> string -> Async<string> =
        define ListName (fun store gate _ scope principal args -> listWith store gate scope principal args)

    /// The `mfact:` reference kind the assistant's answer gate resolves the
    /// tools' references through, over the modelled fact store, the fact
    /// tier's disclosure gate and the metric registry `services` composed:
    /// the record re-read in the turn's scope, judged at the tool-result
    /// surface as the tools judge it, and rendered as they render it.
    /// `FactsCompose.withModelledFactTools` registers it beside the tools.
    let citationKind (services: IServiceProvider) : ICitableReferenceKind =
        let policy =
            ServiceComposition.tryService<ModelledRunModePolicy> services
            |> Option.defaultValue ModelledRunModePolicy.defaults

        ModelledFactCitation.composedWithRunModes
            policy.AssistantRunModes
            (ServiceComposition.tryService<IModelledFactStore> services)
            (ServiceComposition.tryService<IFactDisclosureGate> services)
            (ServiceComposition.tryService<Grounding.IMetricRegistry> services)
        :> ICitableReferenceKind

    /// Both tools with their executors, as `FactsCompose.withModelledFactTools`
    /// declares them.
    let tools: (AIToolDefinition * (HttpContext -> string -> Async<string>)) list = [
        queryDefinition, executeQuery
        listDefinition, executeList
    ]