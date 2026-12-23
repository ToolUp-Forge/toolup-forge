// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.Platform.Tests.InProcess.DatasetModelRegistryTests

// ─── A dataset model over a module's fact tables, and views over it ───
//
// What this pack pins:
//
//   1. **The declarations.** A modelled table the module does not declare, a
//      modelled table with no description, a measure publishing no registered
//      metric and a relation naming an unmodelled table are each refused by
//      name, at preflight and by the registry alike; a well-formed model lowers
//      to a Fuaran.DB model whose columns carry the tables' own descriptions.
//   2. **The views.** A view reading a column the model does not name, or
//      joining along a relation it does not declare, is refused by name; a
//      view is one method tool, listed in the method profile, whose answer
//      names the view, its version, the pipeline hash and the model hash.
//   3. **The gate stays the authority.** A view the model admits over a table
//      the gate withholds answers withheld cells, not values.
//   4. **Joins through the model.** The relation check admits a join along a
//      declared relation, refuses an undeclared one by name before anything is
//      read, and a withheld cell withholds the joined column.
//   5. **What the assistant reads.** `describe_dataset_model` answers from the
//      caller's projection: a table the gate withholds whole is not named, and
//      every table carries its own description, modelled or not.
//   6. **What the policy refuses.** Admitted through `Fuaran.DB`'s policy
//      over a registered model, a derivation branching on a column granted
//      only in aggregate is refused at its step, and the aggregate over that
//      column is admitted.

open System
open Expecto
open Fuaran.Core
open Fuaran.Compute
open ToolUp.Platform
open ToolUp.Platform.Compose
open ToolUp.Platform.Grounding
open ToolUp.Platform.VectorKnowledgeTypes
open ToolUp.Platform.Scope.StorageScopeResolver
open Fuaran.Facts
open ToolUp.Facts
open ToolUp.Platform.Tests.InProcess.FactRenderToolTests.RenderFixtures

// ─── Fixtures ───────────────────────────────────────────────────────

let openMargins: FactTableDefinition = {
    margins with
        Id = "daily-margin-open"
        Columns = [ FactTableDefinition.column "margin" FactTableValueShape.Scalar ]
}

let private metric (id: string) : MetricDefinition = {
    ToolUp.Platform.Tests.KernelFixtures.metric id id "GBP" "currency" "" with
        Direction = HigherIsBetter
}

let private describe (table: FactTableDefinition) (column: string) : FactTableDescriptionRegistration = {
    Module = "trade"
    Description = {
        TableId = table.Id
        Description = sprintf "What %s holds." table.Id
        Columns = [ column, sprintf "The %s of a site on a day." column ]
    }
}

let keys = [
    FactBrowseSlice.SubjectColumn, FactBrowseSlice.SubjectColumn
    FactBrowseSlice.FromColumn, FactBrowseSlice.FromColumn
]

let model: DatasetModelDeclaration = {
    Tables = [ trade.Id; openMargins.Id; margins.Id ]
    Relations = [
        {
            Name = "trade-margin"
            Left = trade.Id
            Right = openMargins.Id
            On = keys
        }
        {
            Name = "trade-restricted-margin"
            Left = trade.Id
            Right = margins.Id
            On = keys
        }
    ]
    Measures = [
        {
            Name = "total revenue"
            Table = trade.Id
            Column = "revenue"
            Aggregate = "sum"
            Publishes = "total-revenue"
        }
    ]
}

/// The joined view: subject, day, revenue, margin and revenue less margin,
/// for revenue above `min`.
let private joinedPipeline (table: string) : Transform list = [
    Join(Ref table, keys, Left)
    Filter(Binary(Gt, Col "revenue", Param "min"))
    Project [
        FactBrowseSlice.SubjectColumn, FactBrowseSlice.SubjectColumn
        FactBrowseSlice.FromColumn, FactBrowseSlice.FromColumn
        "revenue", "revenue"
        "margin", "margin"
    ]
    Derive("net", Binary(Sub, Col "revenue", Col "margin"))
]

let private column (name: string) : FactViewColumn = {
    Name = name
    Description = sprintf "The view's %s." name
}

let view (id: string) (table: string) (pipeline: Transform list) : FactViewDefinition = {
    Id = id
    Version = "1.0.0"
    Description = "Revenue less margin per site and day."
    Table = table
    Parameters = [
        {
            Name = "min"
            Type = "decimal"
            Description = "The least revenue a row keeps."
            Required = true
        }
    ]
    Columns = [ "subject"; "period_from"; "revenue"; "margin"; "net" ] |> List.map column
    Pipeline = DataFrameCodec.encodePipeline pipeline
}

let composition
    (model: DatasetModelDeclaration)
    (descriptions: FactTableDescriptionRegistration list)
    (views: FactViewDefinition list)
    : FactTableComposition =
    {
        Tables = [
            for t in [ trade; margins; openMargins ] do
                {
                    FactTableRegistration.Module = "trade"
                    Definition = t
                }
        ]
        Metrics = [
            for id in [ "revenue"; "margin"; "total-revenue" ] do
                {
                    MetricRegistration.Module = "trade"
                    Definition = metric id
                }
        ]
        Subjects = []
        Bindings = []
        Descriptions = descriptions
        DatasetModels = [ { Module = "trade"; Model = model } ]
        Views =
            views
            |> List.map (fun v -> {
                FactViewRegistration.Module = "trade"
                View = v
            })
    }

let described = [
    describe trade "revenue"
    describe margins "margin"
    describe openMargins "margin"
]

let registryOf (c: FactTableComposition) : DatasetModelRegistry =
    match DatasetModelRegistry.check c with
    | Ok r -> r
    | Error refusals ->
        failtestf "the model was refused: %s" (refusals |> List.map DatasetModelRefusal.describe |> String.concat "; ")

let private codesOf (c: FactTableComposition) : string list =
    match DatasetModelRegistry.check c with
    | Ok _ -> failtest "the model registered, and should have been refused"
    | Error refusals -> refusals |> List.map DatasetModelRefusal.code

let private viewRefusals (c: FactTableComposition) : ViewRefusal list =
    match ViewRegistry.check (registryOf c) c.Views with
    | Ok _ -> failtest "the views registered, and should have been refused"
    | Error refusals -> refusals

let viewsOf (c: FactTableComposition) : RegisteredView list =
    match ViewRegistry.check (registryOf c) c.Views with
    | Ok views -> views
    | Error refusals ->
        failtestf "the views were refused: %s" (refusals |> List.map ViewRefusal.describe |> String.concat "; ")

/// A world with the revenue table, the restricted margin table and the open
/// one, each written for three days and two sites.
let joinWorld () : World =
    let storage =
        ToolUp.Platform.Tests.Contracts.InMemoryBlobStorage.InMemoryBlobStorage()

    let events =
        ToolUp.Platform.Infra.InMemoryEventStore.InMemoryEventStore() :> IEventStore

    let ticks = ref 0

    let clock () =
        ticks.Value <- ticks.Value + 1
        day1.AddDays(10.0).AddSeconds(float ticks.Value)

    let tables =
        FactTableRegistry.build [
            for t in [ trade; margins; openMargins ] do
                {
                    FactTableRegistration.Module = "trade"
                    Definition = t
                }
        ] [ BindAllFactTables DefaultFactTableWriter.Destination ]

    let store =
        BlobFactStore.createWithRegistryAndClock storage events (Some registry) clock

    let writer =
        DefaultFactTableWriter.createWithClock store storage events tables (Some registry) clock

    let gate = OverlayGate(FactDisclosureGate(store, events))
    let scopeId = "team-" + Guid.NewGuid().ToString "N"

    let w = {
        Deps = {
            Tables = tables
            Writer = Some writer
            Store = store
            Gate = gate
            Registry = Some registry
            Clock = clock
            Views = None
        }
        Gate = gate
        Scope =
            ScopeResolution.ofStorageScope {
                ScopeId = scopeId
                Container = "container-" + scopeId
                Persist = true
            }
    }

    seed writer w.Scope trade "revenue"
    seed writer w.Scope margins "margin"
    seed writer w.Scope openMargins "margin"
    w

let private sliceArgs (table: string) (extra: string) : string =
    sprintf
        """{"table":"%s","period_from":"%s","period_to":"%s"%s}"""
        table
        (day1.ToString "yyyy-MM-dd")
        ((day1.AddDays 3.0).ToString "yyyy-MM-dd")
        extra

let private factIdOf (w: World) (table: string) (metric: string) (site: string) (offset: int) : string =
    match
        FactBrowseHandler.querySeries w.Deps w.Scope "u" {
            TableId = table
            Metric = metric
            SubjectPrefix = []
            SubjectLevel = None
            PeriodFrom = day1
            PeriodTo = day1.AddDays 3.0
            MaxPoints = FactBrowseApi.MaxSeriesPoints
            View = None
            Grain = None
        }
        |> Async.RunSynchronously
    with
    | Ok s ->
        s.Points
        |> List.find (fun p -> List.last p.SubjectPath = site && p.PeriodFrom = day1.AddDays(float offset))
        |> _.FactId
    | Error e -> failtestf "series: %A" e

let permitting (policy: string) : DisclosurePolicyResolver =
    fun p _ -> if p = policy then Some true else None

let private tests1 =
    testList "Dataset model declarations" [

        test "a well-formed model lowers to Fuaran.DB, its columns described by the tables' own descriptions" {
            let registry = registryOf (composition model described [])
            let m = List.exactlyOne registry.Models

            Expect.stringStarts m.Hash "sha256:" "the model hash"
            Expect.equal (m.Hash.Length) 71 "64 hex digits"

            let revenue =
                Fuaran.DB.Model.tryColumn "daily-trade.revenue" m.Model
                |> Option.map (fun (_, c) -> c.Field.Description)

            Expect.equal revenue (Some(Some "The revenue of a site on a day.")) "the description is the table's own"

            Expect.equal
                (registry.TryModelOf trade.Id |> Option.map _.Module)
                (Some "trade")
                "the trade table is modelled"
        }

        test "a modelled table the module does not declare is refused by name" {
            let c =
                composition
                    {
                        model with
                            Tables = model.Tables @ [ "daily-cost" ]
                    }
                    described
                    []

            Expect.contains (codesOf c) FactTablePreflight.ModelTableUndeclaredRule "the rule"
        }

        test "a modelled table with no description is refused by name" {
            let c =
                composition model [ describe trade "revenue"; describe openMargins "margin" ] []

            Expect.equal (codesOf c) [ FactTablePreflight.ModelTableUndescribedRule ] "the one rule"
        }

        test "a measure naming no registered metric is refused by name" {
            let c =
                composition
                    {
                        model with
                            Measures = [
                                {
                                    model.Measures.Head with
                                        Publishes = "net-revenue"
                                }
                            ]
                    }
                    described
                    []

            Expect.equal (codesOf c) [ FactTablePreflight.MeasureMetricUndeclaredRule ] "the one rule"
        }

        test "a relation naming a table the model does not model is refused by name" {
            let c =
                composition
                    {
                        model with
                            Relations = [
                                {
                                    model.Relations.Head with
                                        Right = "daily-cost"
                                }
                            ]
                    }
                    described
                    []

            Expect.equal (codesOf c) [ FactTablePreflight.ModelTableUndeclaredRule ] "the one rule"
        }

        test "the composition preflight reports the same refusals as errors" {
            let c = composition model [ describe trade "revenue" ] []
            let defects = FactTablePreflight.defects c

            Expect.isTrue
                (defects
                 |> List.exists (fun d -> d.RuleCode = FactTablePreflight.ModelTableUndescribedRule))
                "reported at preflight"

            match FactTablePreflight.toValidationResult defects with
            | ToolUp.Platform.ConfigValidation.ValidationResult.Error message ->
                Expect.stringContains message "daily-margin" "names the table"
            | other -> failtestf "expected the preflight to refuse, got %A" other
        }
    ]

let private tests2 =
    testList "Views over a dataset model" [

        test "a view reading a column the model does not name is refused by name" {
            let pipeline = [ Project [ "cost", "cost" ] ]

            let c =
                composition model described [
                    {
                        view "costs" trade.Id pipeline with
                            Parameters = []
                            Columns = [ column "cost" ]
                    }
                ]

            match viewRefusals c with
            | [ ViewRefusal.ModelCheck("costs", "UnknownColumn", reason) ] ->
                Expect.stringContains reason "cost" "names the column"
            | other -> failtestf "expected the unknown-column refusal, got %A" other
        }

        test "a view joining along a relation the model does not declare is refused by name" {
            let pipeline = [
                Join(Ref openMargins.Id, [ FactBrowseSlice.PathColumn, FactBrowseSlice.PathColumn ], Left)
                Project [ "revenue", "revenue" ]
            ]

            let c =
                composition model described [
                    {
                        view "undeclared" trade.Id pipeline with
                            Parameters = []
                            Columns = [ column "revenue" ]
                    }
                ]

            match viewRefusals c with
            | [ ViewRefusal.ModelCheck("undeclared", "UnrelatedJoin", reason) ] ->
                Expect.stringContains reason "it declares: subject = subject" "names the relations that are declared"
            | other -> failtestf "expected the unrelated-join refusal, got %A" other
        }

        test "a view carrying a kmeans or a bootstrap step is refused, naming the step" {
            let steps = [
                "kmeans", KMeans(KMeansSpec.create [ "revenue", Col "revenue" ] 2 7L)
                "bootstrap",
                Bootstrap(
                    BootstrapSpec.create
                        [
                            {
                                Name = "total"
                                Fn = Sum
                                Of = "revenue"
                                Weight = None
                            }
                        ]
                        50
                        7L
                )
            ]

            for name, step in steps do
                let c =
                    composition model described [
                        {
                            view "resampled" trade.Id [ step ] with
                                Parameters = []
                                Columns = [ column "cluster" ]
                        }
                    ]

                match viewRefusals c with
                | [ ViewRefusal.ModelCheck("resampled", "StepNotAdmitted", reason) ] ->
                    Expect.stringContains reason (sprintf "'%s'" name) "names the step by its wire spelling"
                | other -> failtestf "expected the step-not-admitted refusal for %s, got %A" name other
        }

        test "a view whose declared columns are not its result's is refused" {
            let c =
                composition model described [
                    {
                        view "net" trade.Id (joinedPipeline openMargins.Id) with
                            Columns = [ column "net" ]
                    }
                ]

            match viewRefusals c with
            | [ ViewRefusal.ColumnsDisagree("net", [ "net" ], _) ] -> ()
            | other -> failtestf "expected the columns refusal, got %A" other
        }

        test "a view is one method tool, listed in the profile, and its answer carries its identity" {
            let w = joinWorld ()

            let c =
                composition model described [ view "net_by_site" trade.Id (joinedPipeline openMargins.Id) ]

            let views = viewsOf c
            let registered = List.exactlyOne views

            let profile =
                match MethodRegistry.register (ViewRegistry.bindings views) with
                | Ok p -> p
                | Error refusals ->
                    failtestf
                        "the view's card was refused: %s"
                        (refusals |> List.map MethodRegistrationRefusal.describe |> String.concat "; ")

            Expect.stringContains profile.Fragment "view_net_by_site" "listed in the profile"

            let tool =
                profile.Tools |> List.find (fun t -> t.Definition.Name = "view_net_by_site")

            let text =
                tool.Answer w.Deps w.Scope "u" (sliceArgs trade.Id ""","min":0""")
                |> Async.RunSynchronously

            Expect.stringContains text "net_by_site" "the view"
            Expect.stringContains text "1.0.0" "its version"
            Expect.stringContains text registered.PipelineHash "the pipeline hash"
            Expect.stringContains text registered.ModelHash "the model hash"
        }

        test "a view the model admits over a table the gate withholds answers withheld cells, not values" {
            let w = joinWorld ()

            let c =
                composition model described [ view "restricted_net" trade.Id (joinedPipeline margins.Id) ]

            let registered = List.exactlyOne (viewsOf c)

            let request = {
                TableId = trade.Id
                PeriodFrom = day1
                PeriodTo = day1.AddDays 3.0
                PathPrefix = []
                Metrics = []
                Pipeline = registered.Definition.Pipeline
            }

            let read table =
                FactBrowseHandler.querySlice w.Deps w.Scope "u" {
                    TableId = table
                    PeriodFrom = day1
                    PeriodTo = day1.AddDays 3.0
                    SubjectPrefix = []
                    Metrics = []
                }
                |> Async.RunSynchronously
                |> function
                    | Ok s -> s
                    | Error e -> failtestf "slice: %A" e

            match
                ViewRegistry.evaluate
                    registered
                    (Map.ofList [ "min", Decimal "0" ])
                    request
                    (read trade.Id)
                    [ margins.Id, read margins.Id ]
                    DateTime.UtcNow
            with
            | Error refusal -> failtestf "expected a result, got %s" (PipelineRefusal.describe refusal)
            | Ok result ->
                Expect.equal result.View "restricted_net" "the view's identity"

                Expect.equal
                    (result.Result.Withheld |> List.map _.Column |> Set.ofList)
                    (set [ "margin"; "net" ])
                    "the restricted margin and what reads it are withheld"
        }
    ]

let private tests3 =
    testList "Joins through the dataset model" [

        let profileOver (registry: DatasetModelRegistry) =
            PipelineProfile.defaultProfile
            |> PipelineProfile.withSteps [ "join" ]
            |> PipelineProfile.withRelationCheck (DatasetModelRegistry.relationCheck (permitting "none") registry)
            |> PipelineProfile.register
            |> function
                | Ok p -> p
                | Error e -> failtestf "profile: %A" e

        let answer (w: World) profile (pipeline: Transform list) =
            PipelineTool.answerUnder (Some profile) w.Deps w.Scope "u" (pipelineArgs trade.Id "revenue" 3 pipeline)
            |> Async.RunSynchronously

        let along = [
            Join(Ref openMargins.Id, keys, Left)
            Project [
                "subject", "subject"
                "period_from", "period_from"
                "revenue", "revenue"
                "margin", "margin"
            ]
        ]

        test "a join along a declared relation is admitted" {
            let w = joinWorld ()
            let profile = profileOver (registryOf (composition model described []))

            match answer w profile along with
            | Ok result -> Expect.equal result.Rows 6 "one row per subject and day"
            | Error refusal -> failtestf "expected a result, got %s" (PipelineRefusal.describe refusal)
        }

        test "a join along keys no relation declares is refused by name before anything is read" {
            let w = joinWorld ()
            let profile = profileOver (registryOf (composition model described []))

            let off = [
                Join(Ref openMargins.Id, [ FactBrowseSlice.PathColumn, FactBrowseSlice.PathColumn ], Left)
            ]

            match answer w profile off with
            | Error(PipelineRefusal.JoinRefused(1, reason)) ->
                Expect.stringContains reason "it declares: subject = subject" "names a relation"
            | other -> failtestf "expected the join refusal, got %A" other

            Expect.isEmpty w.Gate.Surfaces "nothing was read"
        }

        test "a withheld cell withholds the joined column" {
            let w = joinWorld ()
            let profile = profileOver (registryOf (composition model described []))
            w.Gate.Deny [ factIdOf w openMargins.Id "margin" "s2" 1 ]

            match answer w profile along with
            | Ok result -> Expect.equal (result.Withheld |> List.map _.Column) [ "margin" ] "the joined column"
            | Error refusal -> failtestf "expected a result, got %s" (PipelineRefusal.describe refusal)
        }
    ]

let private tests4 =
    testList "describe_dataset_model" [

        let tablesOf (text: string) =
            use doc = System.Text.Json.JsonDocument.Parse text

            [
                for m in doc.RootElement.GetProperty("models").EnumerateArray() do
                    for t in m.GetProperty("tables").EnumerateArray() do
                        t.GetProperty("name").GetString(),
                        (match t.TryGetProperty "description" with
                         | true, d -> Some(d.GetString())
                         | _ -> None)
            ]

        test "a table the gate withholds whole is not named; every table carries its own description" {
            let registry = registryOf (composition model described [])

            let text =
                DatasetModelTools.answer registry DisclosurePolicyResolver.denyUnknown """{"part":"tables"}"""

            let tables = tablesOf text

            Expect.equal (tables |> List.map fst) [ trade.Id; openMargins.Id ] "the restricted table is not named"

            Expect.equal
                (tables |> List.map snd)
                [ Some "What daily-trade holds."; Some "What daily-margin-open holds." ]
                "each table's own description"
        }

        test "a resolver permitting the policy shows the restricted table" {
            let registry = registryOf (composition model described [])

            let text =
                DatasetModelTools.answer registry (permitting "trade-figures") """{"part":"tables"}"""

            Expect.contains (tablesOf text |> List.map fst) margins.Id "shown"
        }

        test "an unmodelled table is described as before, beside a modelled one" {
            let partial = {
                model with
                    Tables = [ trade.Id; openMargins.Id ]
                    Relations = [ model.Relations.Head ]
            }

            let registry = registryOf (composition partial described [])

            Expect.equal
                (registry.TryDescription margins.Id |> Option.map _.Description)
                (Some "What daily-margin holds.")
                "the unmodelled table's description"

            Expect.equal
                (registry.TryDescription trade.Id |> Option.map _.Description)
                (Some "What daily-trade holds.")
                "the modelled table's description"

            Expect.isNone (registry.TryModelOf margins.Id) "not modelled"
        }

        test "measures name the metric they publish" {
            let registry = registryOf (composition model described [])

            let text =
                DatasetModelTools.answer registry DisclosurePolicyResolver.denyUnknown """{"part":"measures"}"""

            Expect.stringContains text "\"publishes\":\"total-revenue\"" "the published metric"
        }
    ]

// ─── Subject levels as columns ──────────────────────────────────────

/// The sites hierarchy the fixtures' tables sit in: a region, then a site.
let private sites: SubjectDefinition = {
    Id = "sites"
    Name = "Sites"
    Levels = [ "region"; "site" ]
    Calendar = None
}

/// A daily target per region: one level above the trade table's sites.
let private regionalTargets: FactTableDefinition = {
    trade with
        Id = "regional-target"
        Level = "region"
        Columns = [ FactTableDefinition.column "target" FactTableValueShape.Scalar ]
}

/// The trade table and the regional targets, related on the region they
/// share and the day.
let private levelModel (on: (string * string) list) : DatasetModelDeclaration = {
    Tables = [ trade.Id; regionalTargets.Id ]
    Relations = [
        {
            Name = "site-region"
            Left = trade.Id
            Right = regionalTargets.Id
            On = on
        }
    ]
    Measures = []
}

let private sharedLevel = [ "region", "region"; FactBrowseSlice.FromColumn, FactBrowseSlice.FromColumn ]

/// A composition over the two tables, with the sites hierarchy registered.
let private levelComposition (model: DatasetModelDeclaration) (views: FactViewDefinition list) : FactTableComposition = {
    composition model [ describe trade "revenue"; describe regionalTargets "target" ] views with
        Tables = [
            for t in [ trade; regionalTargets ] do
                {
                    FactTableRegistration.Module = "trade"
                    Definition = t
                }
        ]
        Metrics = [
            for id in [ "revenue"; "target" ] do
                {
                    MetricRegistration.Module = "trade"
                    Definition = metric id
                }
        ]
        Subjects = [
            {
                SubjectRegistration.Module = "trade"
                Definition = sites
            }
        ]
}

/// The target a region holds on `day` (0-based).
let private targetOn (day: int) : decimal = decimal (5000 + 10 * day)

let private awaited label (r: Async<Result<'T, 'E>>) : 'T =
    match Async.RunSynchronously r with
    | Ok v -> v
    | Error e -> failtestf "%s: %A" label e

/// A world with the trade table written per site and the regional targets
/// per region, for three days, over a registry holding the sites hierarchy.
let private levelWorld () : World =
    let registry =
        MetricRegistry.build [
            for id in [ "revenue"; "target" ] do
                {
                    MetricRegistration.Module = "trade"
                    Definition = metric id
                }
        ] [
            {
                SubjectRegistration.Module = "trade"
                Definition = sites
            }
        ]

    let storage =
        ToolUp.Platform.Tests.Contracts.InMemoryBlobStorage.InMemoryBlobStorage()

    let events =
        ToolUp.Platform.Infra.InMemoryEventStore.InMemoryEventStore() :> IEventStore

    let ticks = ref 0

    let clock () =
        ticks.Value <- ticks.Value + 1
        day1.AddDays(10.0).AddSeconds(float ticks.Value)

    let tables =
        FactTableRegistry.build [
            for t in [ trade; regionalTargets ] do
                {
                    FactTableRegistration.Module = "trade"
                    Definition = t
                }
        ] [ BindAllFactTables DefaultFactTableWriter.Destination ]

    let store =
        BlobFactStore.createWithRegistryAndClock storage events (Some registry) clock

    let writer =
        DefaultFactTableWriter.createWithClock store storage events tables (Some registry) clock

    let gate = OverlayGate(FactDisclosureGate(store, events))
    let scopeId = "team-" + Guid.NewGuid().ToString "N"

    let w = {
        Deps = {
            Tables = tables
            Writer = Some writer
            Store = store
            Gate = gate
            Registry = Some registry
            Clock = clock
            Views = None
        }
        Gate = gate
        Scope =
            ScopeResolution.ofStorageScope {
                ScopeId = scopeId
                Container = "container-" + scopeId
                Persist = true
            }
    }

    seed writer w.Scope trade "revenue"

    let targets: FactTableRow list = [
        for day in 0..2 do
            let from = day1.AddDays(float day)

            {
                Subject = [ "north" ]
                Period = ToolUp.Platform.Tests.KernelFixtures.period from (from.AddDays 1.0) None
                Values = Map.ofList [ "target", ToolUp.Platform.Tests.KernelFixtures.scalar (targetOn day) ]
            }
    ]

    let opened = awaited "open" (writer.OpenRun(w.Scope, regionalTargets.Id))
    awaited "write" (writer.WriteRows(w.Scope, opened.RunId, targets)) |> ignore
    awaited "commit" (writer.Commit(w.Scope, opened.RunId)) |> ignore
    w

/// The slice of `table` over the fixtures' three days, as `w` serves it.
let private sliceIn (w: World) (table: string) : FactSlice =
    FactBrowseHandler.querySlice w.Deps w.Scope "u" {
        TableId = table
        PeriodFrom = day1
        PeriodTo = day1.AddDays 3.0
        SubjectPrefix = []
        Metrics = []
    }
    |> awaited "slice"

/// `view` evaluated over the trade table's slice and the slices it joins.
let private evaluated (w: World) (view: RegisteredView) : ViewResult =
    let request = {
        TableId = trade.Id
        PeriodFrom = day1
        PeriodTo = day1.AddDays 3.0
        PathPrefix = []
        Metrics = []
        Pipeline = view.Definition.Pipeline
    }

    match
        ViewRegistry.evaluate
            view
            Map.empty
            request
            (sliceIn w trade.Id)
            (view.Joins |> List.map (fun t -> t, sliceIn w t))
            DateTime.UtcNow
    with
    | Ok result -> result
    | Error refusal -> failtestf "expected a result, got %s" (PipelineRefusal.describe refusal)

/// One column of a view's result, as cells.
let private resultCells (result: ViewResult) (name: string) : Cell list =
    match ColumnCodec.decode result.Result.Table with
    | Ok(Embedded table) ->
        match Table.tryColumn name table with
        | Some c -> Column.toCells c
        | None -> failtestf "no column '%s' in %A" name (Table.columnNames table)
    | other -> failtestf "the result did not decode: %A" other

/// A parameterless view over the trade table.
let private keyView (id: string) (pipeline: Transform list) (columns: string list) : FactViewDefinition = {
    view id trade.Id pipeline with
        Parameters = []
        Columns = columns |> List.map column
}

let private sliceCell (path: string list) (day: int) : FactSliceCell = {
    Metric = "revenue"
    FactId = sprintf "f-%s-%d" (String.concat "-" path) day
    Subject = "sites/" + String.concat ">" path
    SubjectPath = path
    PeriodFrom = day1.AddDays(float day)
    PeriodTo = day1.AddDays(float day + 1.0)
    PeriodLabel = None
    Value = Some 1M
    Rendering = Some "1"
    AsOf = day1
    Freshness = "fresh"
    WithheldPolicy = None
    RankDescending = None
    RankAscending = None
}

let private builtOk (r: Result<Table, string>) : Table =
    match r with
    | Ok t -> t
    | Error e -> failtestf "the slice was refused: %s" e

/// A metric registry over one hierarchy with `levels`, and a table at its
/// last level carrying `metrics`, for the collision checks.
let private clashing (levels: string list) (metrics: string list) =
    let hierarchy: SubjectDefinition = {
        Id = "clash"
        Name = "Clash"
        Levels = levels
        Calendar = None
    }

    let table: FactTableDefinition = {
        trade with
            Id = "clashing"
            Hierarchy = hierarchy.Id
            Level = List.last levels
            Columns =
                metrics
                |> List.map (fun m -> FactTableDefinition.column m FactTableValueShape.Scalar)
    }

    let registration = {
        FactTableRegistration.Module = "trade"
        Definition = table
    }

    hierarchy, registration

let private validatorVerdict (hierarchy: SubjectDefinition) (registration: FactTableRegistration) =
    let metrics =
        MetricRegistry.build [
            for c in registration.Definition.Columns do
                {
                    MetricRegistration.Module = "trade"
                    Definition = metric c.Metric
                }
        ] [
            {
                SubjectRegistration.Module = "trade"
                Definition = hierarchy
            }
        ]

    let tables =
        FactTableRegistry.build [ registration ] [ BindAllFactTables DefaultFactTableWriter.Destination ]

    let validator =
        FactTableLevelColumnsValidator((fun () -> Some metrics), (fun () -> Some tables))
        :> ToolUp.Platform.ConfigValidation.IConfigValidator

    validator.Validate() |> Async.RunSynchronously

let private tests5 =
    testList "Subject levels as columns" [

        test "a slice carries one column per level after subject_path, and every existing column as it was" {
            let cells = [ sliceCell [ "north"; "s1" ] 0; sliceCell [ "north"; "s2" ] 1 ]

            let leveled =
                builtOk (FactBrowseSlice.buildWithLevels [ "region"; "site" ] [ "revenue" ] cells)

            let plain = builtOk (FactBrowseSlice.build [ "revenue" ] cells)

            let names (t: Table) = t.Schema |> List.map _.Name

            Expect.equal
                (names leveled |> List.take 5)
                [
                    FactBrowseSlice.RowColumn
                    FactBrowseSlice.SubjectColumn
                    FactBrowseSlice.PathColumn
                    "region"
                    "site"
                ]
                "the level columns follow subject_path, root first"

            Expect.equal
                (names leveled |> List.filter (fun n -> n <> "region" && n <> "site"))
                (names plain)
                "every other column keeps its name and order"

            for field in plain.Schema do
                Expect.equal
                    (leveled.Schema |> List.find (fun f -> f.Name = field.Name))
                    field
                    (sprintf "column '%s' keeps its type" field.Name)

                Expect.equal
                    (Table.tryColumn field.Name leveled |> Option.map Column.toCells)
                    (Table.tryColumn field.Name plain |> Option.map Column.toCells)
                    (sprintf "column '%s' keeps its values" field.Name)

            Expect.equal
                (Table.tryColumn "site" leveled |> Option.map Column.toCells)
                (Some [ Str "s1"; Str "s2" ])
                "each row's member id at the level"
        }

        test "a row above a level carries null in that level's column" {
            let t =
                builtOk (FactBrowseSlice.buildWithLevels [ "region"; "site" ] [ "revenue" ] [ sliceCell [ "north" ] 0 ])

            Expect.equal (Table.tryColumn "region" t |> Option.map Column.toCells) (Some [ Str "north" ]) "its region"
            Expect.equal (Table.tryColumn "site" t |> Option.map Column.toCells) (Some [ Null ]) "no site"
        }

        test "a table's levels run from its hierarchy's root down to its own" {
            Expect.equal
                (FactBrowseSlice.tableLevels [ "region"; "site"; "till" ] "site")
                [ "region"; "site" ]
                "root first"

            Expect.equal (FactBrowseSlice.tableLevels [ "region"; "site" ] "till") [] "a level not in the hierarchy"
        }

        test "each kind of collision is named, and a slice built over one is refused" {
            let cases = [
                [ "region"; "subject" ], [ "revenue" ], FactSliceLevelCollision.FixedColumn "subject"
                [ "region"; "revenue" ], [ "revenue" ], FactSliceLevelCollision.MetricColumn("revenue", "revenue")
                [ "region"; "revenue/fact_id" ],
                [ "revenue" ],
                FactSliceLevelCollision.MetricColumn("revenue/fact_id", "revenue")
                [ "region"; "region"; "site" ], [ "revenue" ], FactSliceLevelCollision.RepeatedLevel "region"
            ]

            for levels, metrics, expected in cases do
                Expect.equal (FactBrowseSlice.levelCollisions levels metrics) [ expected ] (sprintf "%A" expected)

                match FactBrowseSlice.buildWithLevels levels metrics [] with
                | Error reason ->
                    Expect.stringContains reason (FactBrowseSlice.describeCollision expected) "names the collision"
                | Ok _ -> failtestf "a slice over %A was built" expected
        }

        test "the startup check refuses each collision by its rule, naming the table" {
            let cases = [
                [ "region"; "subject" ], [ "revenue" ]
                [ "region"; "revenue" ], [ "revenue" ]
                [ "region"; "revenue/fact_id" ], [ "revenue" ]
                [ "region"; "region"; "site" ], [ "revenue" ]
            ]

            for levels, metrics in cases do
                let hierarchy, registration = clashing levels metrics

                match validatorVerdict hierarchy registration with
                | ToolUp.Platform.ConfigValidation.ValidationResult.Error message ->
                    Expect.stringContains message FactTableLevelColumns.CollisionRule (sprintf "%A: the rule" levels)
                    Expect.stringContains message "clashing" (sprintf "%A: the table" levels)
                | other -> failtestf "expected %A to be refused, got %A" levels other

            let hierarchy, registration = clashing [ "region"; "site" ] [ "revenue" ]

            Expect.equal
                (validatorVerdict hierarchy registration)
                ToolUp.Platform.ConfigValidation.ValidationResult.Ok
                "a table with no collision starts"
        }

        test "a modelled table whose level collides is refused by the registry by the same rule" {
            let hierarchy, registration = clashing [ "region"; "revenue" ] [ "revenue" ]

            let c = {
                composition
                    {
                        Tables = [ registration.Definition.Id ]
                        Relations = []
                        Measures = []
                    } [ describe registration.Definition "revenue" ] [] with
                    Tables = [ registration ]
                    Subjects = [
                        {
                            SubjectRegistration.Module = "trade"
                            Definition = hierarchy
                        }
                    ]
            }

            Expect.equal (codesOf c) [ FactTableLevelColumns.CollisionRule ] "the one rule"
        }

        test "a relation between two tables on a level they share is admitted" {
            let registry = registryOf (levelComposition (levelModel sharedLevel) [])

            Expect.isSome
                (registry.TryModelOf regionalTargets.Id)
                "the regional targets are modelled beside the trade table"

            Expect.equal (registry.LevelsOf trade.Id) [ "region"; "site" ] "the trade table's levels"
            Expect.equal (registry.LevelsOf regionalTargets.Id) [ "region" ] "the regional table's level"
        }

        test "a relation on a level only one table declares is still refused" {
            let c = levelComposition (levelModel [ "site", "site" ]) []

            Expect.contains (codesOf c) "DB-JOIN-DANGLING" "the regional table has no site"
        }

        test "a view joined on a shared level evaluates to the joined rows" {
            let w = levelWorld ()

            let joined = [
                Join(Ref regionalTargets.Id, sharedLevel, Left)
                Project [
                    "site", "site"
                    FactBrowseSlice.FromColumn, FactBrowseSlice.FromColumn
                    "revenue", "revenue"
                    "target", "target"
                ]
                Transform.sortBy [ "site", Asc; FactBrowseSlice.FromColumn, Asc ]
            ]

            let c =
                levelComposition (levelModel sharedLevel) [
                    keyView "site_targets" joined [ "site"; FactBrowseSlice.FromColumn; "revenue"; "target" ]
                ]

            let result = evaluated w (List.exactlyOne (viewsOf c))

            Expect.equal result.Result.Rows 6 "one row per site and day"

            Expect.equal
                (resultCells result "site")
                ([ "s1"; "s1"; "s1"; "s2"; "s2"; "s2" ] |> List.map Str)
                "each site, read from its own column"

            Expect.equal
                (resultCells result "target"
                 |> List.map (function
                     | Decimal d -> FactBrowseSlice.parseDecimal d
                     | other -> failtestf "a target cell %A" other))
                [
                    for _ in 1..2 do
                        for day in 0..2 -> targetOn day
                ]
                "each site's row carries its region's target for the day"

            Expect.isEmpty result.Result.Withheld "nothing withheld"
        }

        test "a view filters and groups on a level with no path parsing" {
            let w = levelWorld ()

            let byRegion = [
                Filter(Binary(Eq, Col "site", Lit(Str "s2")))
                GroupBy(
                    [ "region" ],
                    [
                        {
                            Name = "total"
                            Fn = Sum
                            Of = "revenue"
                            Weight = None
                        }
                    ]
                )
            ]

            let c =
                levelComposition (levelModel sharedLevel) [ keyView "s2_by_region" byRegion [ "region"; "total" ] ]

            let result = evaluated w (List.exactlyOne (viewsOf c))

            Expect.equal (resultCells result "region") [ Str "north" ] "the region key, read as a column"

            Expect.equal
                (resultCells result "total"
                 |> List.map (function
                     | Decimal d -> FactBrowseSlice.parseDecimal d
                     | other -> failtestf "a total cell %A" other))
                [ revenueOn 0 "s2" + revenueOn 1 "s2" + revenueOn 2 "s2" ]
                "site s2's revenue over the three days"
        }

        test "a withheld value stays withheld through a join on a level" {
            let w = levelWorld ()
            w.Gate.Deny [ factIdOf w regionalTargets.Id "target" "north" 1 ]

            let joined = [
                Join(Ref regionalTargets.Id, sharedLevel, Left)
                Project [ "site", "site"; "revenue", "revenue"; "target", "target" ]
            ]

            let c =
                levelComposition (levelModel sharedLevel) [
                    keyView "withheld_targets" joined [ "site"; "revenue"; "target" ]
                ]

            let result = evaluated w (List.exactlyOne (viewsOf c))

            Expect.equal (result.Result.Withheld |> List.map _.Column) [ "target" ] "the joined target is withheld"

            Expect.isTrue
                (resultCells result "target" |> List.forall (fun c -> c = Null))
                "no target value reaches the result"

            Expect.isNonEmpty (resultCells result "site" |> List.filter (fun c -> c <> Null)) "the key still reads"
        }

        test "describe_dataset_model lists each table's level columns" {
            let registry = registryOf (levelComposition (levelModel sharedLevel) [])

            let text =
                DatasetModelTools.answer registry DisclosurePolicyResolver.denyUnknown """{"part":"tables"}"""

            use doc = System.Text.Json.JsonDocument.Parse text

            let levels = [
                for m in doc.RootElement.GetProperty("models").EnumerateArray() do
                    for t in m.GetProperty("tables").EnumerateArray() do
                        t.GetProperty("name").GetString(),
                        [ for l in t.GetProperty("levels").EnumerateArray() -> l.GetString() ]
            ]

            Expect.equal
                levels
                [ trade.Id, [ "region"; "site" ]; regionalTargets.Id, [ "region" ] ]
                "each table's levels"

            Expect.stringContains text "level 'region' of hierarchy 'sites'" "the level column's description"
        }
    ]

/// A registered model with a read limit beside it, so the policy's verdict on
/// a pipeline is decided by its column grants rather than by an undeclared
/// ceiling or group floor.
let private limitedModelOf (registry: DatasetModelRegistry) : Fuaran.DB.ModelNode =
    let m = (List.exactlyOne registry.Models).Model

    let limit: Fuaran.DB.ModelNode = {
        Id = "limit:read"
        Kind =
            Fuaran.DB.NodeKind.Limit {
                Name = "read"
                MaxRows = 1000
                MaxJoins = Some 0
                MaxGroupKeys = Some 2
                MinGroupSize = Some 2
                TimeoutSeconds = Some 30
            }
        Children = []
    }

    {
        m with
            Children = m.Children @ [ limit ]
    }

/// A caller who may read the trade table's revenue only in aggregate, and its
/// rows' existence row by row.
let private aggregateReader: Fuaran.DB.Subject = {
    Principal = "aggregate-reader"
    Attributes = Map.empty
    Grants = [
        {
            Classification = "surfaceable"
            Level = Fuaran.DB.GrantLevel.Aggregate
        }
        {
            Classification = DatasetModelRegistry.existenceClass trade.Id
            Level = Fuaran.DB.GrantLevel.RowLevel
        }
    ]
}

let private perSubject (aggregate: Agg) : Transform list = [
    GroupBy([ FactBrowseSlice.SubjectColumn ], [ aggregate ])
    Limit(Slot.Lit 100, Slot.Lit 0)
]

let private tests6 =
    testList "What the dataset model's policy refuses" [

        test "a derived column branching on an aggregate-only column is refused at its derivation" {
            let model = limitedModelOf (registryOf (composition model described []))

            let branching =
                Derive("high", Case([ Binary(Gt, Col "revenue", Lit(Decimal "100")), Lit(Int 1) ], Lit(Int 0)))
                :: perSubject {
                    Name = "highs"
                    Fn = Sum
                    Of = "high"
                    Weight = None
                }

            match Fuaran.DB.Policy.admit model aggregateReader (Ref trade.Id) branching with
            | Error(Fuaran.DB.PolicyRefusal.AggregateOnly(Fuaran.DB.PolicySite.Step 1, column, _) as refusal) ->
                Expect.equal (column.Table, column.Column) (trade.Id, "revenue") "the branch input is named"
                Expect.equal (Fuaran.DB.Policy.code refusal) "DB-GRANT-AGGREGATE-ONLY" "its refusal code"
            | Error other -> failtestf "refused for another reason: %s" (Fuaran.DB.Policy.describe other)
            | Ok _ -> failtest "a per-row branch on an aggregate-only column was admitted"
        }

        test "an aggregate over the aggregate-only column stays admitted" {
            let model = limitedModelOf (registryOf (composition model described []))

            let summed =
                perSubject {
                    Name = "total"
                    Fn = Sum
                    Of = "revenue"
                    Weight = None
                }

            match Fuaran.DB.Policy.admit model aggregateReader (Ref trade.Id) summed with
            | Ok _ -> ()
            | Error refusal -> failtestf "refused: %s" (Fuaran.DB.Policy.describe refusal)
        }
    ]

let tests =
    testList "Dataset model and views" [ tests1; tests2; tests3; tests4; tests5; tests6 ]