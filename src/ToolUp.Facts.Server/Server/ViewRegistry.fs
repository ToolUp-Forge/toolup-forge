// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

namespace ToolUp.Facts

open Fuaran.Facts
open ToolUp.Facts
open System
open System.Text.Json
open Microsoft.Extensions.DependencyInjection
open Fuaran.Core
open Fuaran.Compute
open Fuaran.DB
open ToolUp.Platform
open ToolUp.Platform.Compose
open ToolUp.Platform.Grounding

// ─── Views over a module's dataset model ─────────────────────────────
//
// A view (`ServerModule.declareViews`) is a named, versioned `Fuaran.Compute`
// pipeline over a module's modelled tables. At registration every view's
// pipeline is decoded step by step (`PipelineTool.decode`), its parameters
// are held to the ones it declares, and it is checked by `Fuaran.DB`'s
// pipeline check against its module's model: a column the model does not
// name, a table it does not hold or a join along a relation it does not
// declare refuses it by name. The walk's output must be a closed column set,
// and exactly the columns the view declares.
//
// A view is evaluated as `evaluate_pipeline` evaluates a pipeline: its
// parameters bound, over the gated slice of its table and of every table it
// joins, through `PipelineTool.evaluateJoined`, so the lineage and the
// withheld rule are that tool's. A pipeline must pass both the model check
// and the gate: the model check decides shape, the gate every cell.
//
// Each view is a method card (`ViewRegistry.bindings`): its description is
// the card's meaning, its parameters the signature, its columns the outputs
// and its evaluator the evaluation above. One tool per view, registered
// through `MethodRegistry.register` beside every other card; there is no
// separate tool for running a view.

/// A view, checked against its module's model.
type RegisteredView = {
    /// The declaring module.
    Module: string
    /// The view as declared.
    Definition: FactViewDefinition
    /// The pipeline, decoded.
    Pipeline: Transform list
    /// The pipeline's canonical hash.
    PipelineHash: string
    /// The hash of the model it was checked against.
    ModelHash: string
    /// The fact tables it joins, in step order.
    Joins: string list
}

/// Why a view was refused at registration. Nothing was registered.
[<RequireQualifiedAccess>]
type ViewRefusal =
    /// The dataset models the view would be checked against were refused.
    | Model of DatasetModelRefusal
    /// The pipeline is not `Fuaran.Compute` wire JSON.
    | Undecodable of view: string * reason: string
    /// The pipeline names a parameter the view does not declare, or the view
    /// declares one its pipeline never names.
    | ParameterMismatch of view: string * undeclared: string list * unused: string list
    /// `Fuaran.DB`'s pipeline check refused the pipeline against the model,
    /// the module declares no model, or the pipeline carries a verb forge does
    /// not yet offer (code `StepNotAdmitted`).
    | ModelCheck of view: string * code: string * reason: string
    /// The walk could not name the result's columns.
    | OpenResult of view: string * reason: string
    /// The result's columns are not the ones the view declares.
    | ColumnsDisagree of view: string * declared: string list * walked: string list

/// Companion helpers for `ViewRefusal`.
[<RequireQualifiedAccess>]
module ViewRefusal =
    /// One sentence naming what to repair.
    let describe (refusal: ViewRefusal) : string =
        let names (xs: string list) =
            if xs.IsEmpty then
                "none"
            else
                xs |> List.map (sprintf "'%s'") |> String.concat ", "

        match refusal with
        | ViewRefusal.Model m -> DatasetModelRefusal.describe m
        | ViewRefusal.Undecodable(v, reason) -> sprintf "view '%s': its pipeline does not decode: %s" v reason
        | ViewRefusal.ParameterMismatch(v, undeclared, unused) ->
            sprintf
                "view '%s': its pipeline names parameters it does not declare (%s) or declares parameters its pipeline never names (%s)"
                v
                (names undeclared)
                (names unused)
        | ViewRefusal.ModelCheck(v, code, reason) ->
            sprintf "view '%s' is refused by its dataset model (%s): %s" v code reason
        | ViewRefusal.OpenResult(v, reason) ->
            sprintf "view '%s': the result's columns cannot be named before it runs: %s" v reason
        | ViewRefusal.ColumnsDisagree(v, declared, walked) ->
            sprintf "view '%s' declares the columns %s and its pipeline answers %s" v (names declared) (names walked)

/// The result of a view: the evaluation, and the identity it was computed
/// under.
type ViewResult = {
    /// The view's id.
    View: string
    /// The view's version.
    Version: string
    /// The pipeline's canonical hash.
    PipelineHash: string
    /// The hash of the model the view was checked against.
    ModelHash: string
    /// The evaluation, as `evaluate_pipeline` answers one.
    Result: PipelineToolResult
}

/// Registering, evaluating and binding views.
[<RequireQualifiedAccess>]
module ViewRegistry =

    /// The fact tables a pipeline joins, in step order.
    let joinedTables (pipeline: Transform list) : string list =
        pipeline
        |> List.choose (function
            | Join(Ref table, _, _) -> Some table
            | _ -> None)
        |> List.distinct

    let private refusalCode (r: Fuaran.DB.PipelineRefusal) : string =
        match r with
        | Fuaran.DB.PipelineRefusal.UnknownColumn _ -> "UnknownColumn"
        | Fuaran.DB.PipelineRefusal.UnknownTable _ -> "UnknownTable"
        | Fuaran.DB.PipelineRefusal.UnrelatedJoin _ -> "UnrelatedJoin"
        | Fuaran.DB.PipelineRefusal.OpenWalk _ -> "OpenWalk"
        | Fuaran.DB.PipelineRefusal.EmbeddedOperand _ -> "EmbeddedOperand"
        | Fuaran.DB.PipelineRefusal.UnboundSortKey _ -> "UnboundSortKey"
        | Fuaran.DB.PipelineRefusal.UnitMismatch _ -> "UnitMismatch"
        | Fuaran.DB.PipelineRefusal.Operand _ -> "Operand"
        | Fuaran.DB.PipelineRefusal.OperandMisused _ -> "OperandMisused"
        | Fuaran.DB.PipelineRefusal.UnresolvedJoinKey _ -> "UnresolvedJoinKey"
        | Fuaran.DB.PipelineRefusal.ExpressionTooLarge _ -> "ExpressionTooLarge"

    /// The code a view carrying a verb forge does not yet offer is refused
    /// under (`PipelineProfile.notOffered`).
    [<Literal>]
    let private NotOfferedCode = "StepNotAdmitted"

    /// Check one view against the model it is declared over. A verb forge does
    /// not yet offer is refused by its wire spelling before the model check,
    /// as `evaluate_pipeline` refuses it: the model check alone does not.
    let checkView (model: RegisteredDatasetModel) (view: FactViewDefinition) : Result<RegisteredView, ViewRefusal> =
        match PipelineTool.decode view.Pipeline with
        | Error refusal -> Error(ViewRefusal.Undecodable(view.Id, PipelineTool.refusalText refusal))
        | Ok pipeline ->
            let named = Transform.paramsOf pipeline
            let declared = view.Parameters |> List.map _.Name
            let undeclared = named |> List.filter (fun p -> not (List.contains p declared))
            let unused = declared |> List.filter (fun p -> not (List.contains p named))

            if not undeclared.IsEmpty || not unused.IsEmpty then
                Error(ViewRefusal.ParameterMismatch(view.Id, undeclared, unused))
            else
                match PipelineProfile.notOffered PipelineProfile.knownSteps pipeline with
                | Some refusal ->
                    Error(
                        ViewRefusal.ModelCheck(view.Id, NotOfferedCode, ToolUp.Facts.PipelineRefusal.describe refusal)
                    )
                | None ->
                    match PipelineCheck.check model.Model (Ref view.Table) pipeline with
                    | Error r -> Error(ViewRefusal.ModelCheck(view.Id, refusalCode r, PipelineCheck.describe r))
                    | Ok(SchemaKnowledge.AtLeast(_, reason)) -> Error(ViewRefusal.OpenResult(view.Id, reason))
                    | Ok(SchemaKnowledge.Closed columns) ->
                        let walked = columns |> List.map _.Name
                        let wanted = view.Columns |> List.map _.Name

                        if walked <> wanted then
                            Error(ViewRefusal.ColumnsDisagree(view.Id, wanted, walked))
                        else
                            Ok {
                                Module = model.Module
                                Definition = view
                                Pipeline = pipeline
                                PipelineHash = IncrementalCodec.pipelineHash pipeline
                                ModelHash = model.Hash
                                Joins = joinedTables pipeline
                            }

    /// Check every view the composition declares against its module's model
    /// (`DatasetModelRegistry.check` first). `Ok` holds every view; `Error`
    /// every refusal found.
    let check
        (models: DatasetModelRegistry)
        (views: FactViewRegistration list)
        : Result<RegisteredView list, ViewRefusal list> =
        let checkedViews =
            views
            |> List.map (fun r ->
                match models.Models |> List.tryFind (fun m -> m.Module = r.Module) with
                | Some model -> checkView model r.View
                | None ->
                    Error(
                        ViewRefusal.ModelCheck(
                            r.View.Id,
                            FactTablePreflight.ModelTableUndeclaredRule,
                            sprintf "module '%s' declares no dataset model" r.Module
                        )
                    ))

        match
            checkedViews
            |> List.collect (function
                | Error e -> [ e ]
                | Ok _ -> [])
        with
        | [] -> Ok(checkedViews |> List.choose Result.toOption)
        | refusals -> Error refusals

    /// The models and the views of a composed app, checked together: the
    /// dataset models (`DatasetModelRegistry.register`), then every view.
    let register (app: ServerApp) : Result<DatasetModelRegistry * RegisteredView list, ViewRefusal list> =
        match DatasetModelRegistry.register app with
        | Error refusals -> Error(refusals |> List.map ViewRefusal.Model)
        | Ok models -> check models app.RegisteredViews |> Result.map (fun views -> models, views)

    /// `register`, refusing the composition, naming every refusal, when one
    /// is found: the startup failure a view outside its model is.
    let registerOrRefuse (app: ServerApp) : DatasetModelRegistry * RegisteredView list =
        match register app with
        | Ok registered -> registered
        | Error refusals ->
            ServiceComposition.refuse (
                CompositionRefusal.InvalidDeclaration(
                    "ViewRegistry.register",
                    refusals |> List.map ViewRefusal.describe |> String.concat "; "
                )
            )

    /// A typed argument as the cell its parameter's type takes, or why not.
    /// An integer is admitted where a decimal is declared.
    let argument (parameter: FactViewParameter) (value: FactViewArgument) : Result<Cell, string> =
        match parameter.Type, value with
        | "string", FactViewArgument.Text s -> Ok(Str s)
        | "integer", FactViewArgument.Integer n -> Ok(Int n)
        | "decimal", FactViewArgument.Decimal d -> Ok(Decimal(d.ToString(Globalization.CultureInfo.InvariantCulture)))
        | "decimal", FactViewArgument.Integer n -> Ok(Decimal(n.ToString(Globalization.CultureInfo.InvariantCulture)))
        | "boolean", FactViewArgument.Boolean b -> Ok(Bool b)
        | _ -> Error(sprintf "parameter '%s' takes a %s" parameter.Name parameter.Type)

    /// A call's argument as the cell its parameter's type takes, or why not.
    let argumentCell (parameter: FactViewParameter) (value: JsonElement) : Result<Cell, string> =
        let typed =
            match value.ValueKind with
            | JsonValueKind.String -> Some(FactViewArgument.Text(value.GetString()))
            | JsonValueKind.Number ->
                match value.TryGetInt32() with
                | true, n -> Some(FactViewArgument.Integer n)
                | _ ->
                    match value.TryGetDecimal() with
                    | true, d -> Some(FactViewArgument.Decimal d)
                    | _ -> None
            | JsonValueKind.True -> Some(FactViewArgument.Boolean true)
            | JsonValueKind.False -> Some(FactViewArgument.Boolean false)
            | _ -> None

        match typed with
        | Some a -> argument parameter a
        | None -> Error(sprintf "parameter '%s' takes a %s" parameter.Name parameter.Type)

    /// `evaluate` over `pipeline`, the view's own with its arguments bound or
    /// a cut of it (`PipelineTool.cutTo`): the result keeps the view's
    /// identity. Pure.
    let private evaluateBound
        (view: RegisteredView)
        (pipeline: Transform list)
        (request: PipelineToolRequest)
        (slice: FactSlice)
        (joined: (string * FactSlice) list)
        (readAt: DateTime)
        : Result<ViewResult, ToolUp.Facts.PipelineRefusal> =
        PipelineTool.evaluateJoined request pipeline slice joined readAt
        |> Result.map (fun result -> {
            View = view.Definition.Id
            Version = view.Definition.Version
            PipelineHash = view.PipelineHash
            ModelHash = view.ModelHash
            Result = result
        })

    /// Evaluate `view` with `arguments` bound, over the gated slice of its
    /// table and the gated slices of the tables it joins (`joined`, by table
    /// id), as `evaluate_pipeline` evaluates a pipeline: the lineage, the
    /// withheld rule, the cap and the record are that tool's. Pure.
    let evaluate
        (view: RegisteredView)
        (arguments: Map<string, Cell>)
        (request: PipelineToolRequest)
        (slice: FactSlice)
        (joined: (string * FactSlice) list)
        (readAt: DateTime)
        : Result<ViewResult, ToolUp.Facts.PipelineRefusal> =
        evaluateBound view (Transform.substitute arguments view.Pipeline) request slice joined readAt

    // ── Each view a method card ───────────────────────────────────

    /// The precondition a call meets when it reads the view's own table.
    [<Literal>]
    let ViewTableCondition = "ViewTable"

    /// The refusal a call's argument earns when it is not of its type.
    [<Literal>]
    let ArgumentCondition = "ViewArgument"

    /// The refusal an evaluation earns when the slice read or the evaluation
    /// refuses.
    [<Literal>]
    let EvaluationCondition = "ViewEvaluation"

    let private parameterType (parameter: FactViewParameter) : Fuaran.MethodCards.ParameterType =
        match parameter.Type with
        | "integer" -> Fuaran.MethodCards.ParameterType.Integer(None, None)
        | "decimal" -> Fuaran.MethodCards.ParameterType.Number(None, None)
        | "boolean" -> Fuaran.MethodCards.ParameterType.Boolean
        | _ -> Fuaran.MethodCards.ParameterType.String []

    /// The definition a view's card binds to: its pipeline's canonical hash,
    /// as a content address.
    let private definitionHash (view: RegisteredView) : string = "sha256:" + view.PipelineHash

    /// The method card a view becomes: its id and version the card's
    /// identity, its pipeline the routine it binds to, its description the
    /// meaning, its parameters the signature and its columns the outputs.
    let card (view: RegisteredView) : Fuaran.MethodCards.Card =
        let v = view.Definition

        {
            Identity = {
                Id = "view." + v.Id
                Version = v.Version
                DefinitionHash = definitionHash view
                Binding = Fuaran.MethodCards.Binding.Routine
                Package = "ToolUp.Facts.Server"
                Determinism = Fuaran.MethodCards.Determinism.Pinned
                Exactness = None
            }
            Meaning = {
                Summary = v.Description
                // The tool text reads the summary and then what it answers, so
                // the answer names the view's outputs rather than repeating it.
                Answers =
                    match v.Columns with
                    | [] -> sprintf "view '%s', over fact table '%s'." v.Id v.Table
                    | columns ->
                        sprintf
                            "the columns %s, over fact table '%s'."
                            (columns |> List.map (fun c -> "'" + c.Name + "'") |> String.concat ", ")
                            v.Table
                Assumes = [ sprintf "The slice reads fact table '%s', the view's own table." v.Table ]
            }
            Applicability = {
                Preconditions = [
                    {
                        Name = ViewTableCondition
                        Statement = sprintf "The call's table is '%s'." v.Table
                        Remedy = sprintf "Pass table '%s'." v.Table
                        Check = None
                    }
                ]
                DoesNotApply = []
                Alternatives = []
                Choice = Fuaran.MethodCards.Choice.Mechanical
            }
            Signature = {
                ToolName = "view_" + v.Id
                Parameters =
                    v.Parameters
                    |> List.map (fun p -> {
                        Name = p.Name
                        Meaning = p.Description
                        Type = parameterType p
                        Required = p.Required
                        Default = None
                    })
                Roles = []
                Seed = None
                Refusals = [
                    {
                        Name = ArgumentCondition
                        Statement = "Every argument is of its parameter's type."
                        Remedy = "Write each argument as its parameter's type."
                        Check = None
                    }
                    {
                        Name = EvaluationCondition
                        Statement = "The view's tables can be read and the view evaluated over them."
                        Remedy =
                            "Narrow the period range or the subject prefix, or read the refusal the slice read gives."
                        Check = None
                    }
                ]
            }
            Outputs = {
                Tables = [
                    {
                        Name = v.Id
                        Meaning = v.Description
                        Columns =
                            v.Columns
                            |> List.map (fun c -> {
                                Name = c.Name
                                Meaning = c.Description
                            })
                    }
                ]
                Diagnostics = []
                Warnings = []
            }
            Interpretation = {
                Rules = [ "A withheld column's cells are empty: its lineage reads a withheld cell." ]
                Say = [ "Present the result; name the view and its version." ]
                NeverSay = [ "Never retype a figure from the result into prose." ]
            }
            Presentation = {
                Blocks = [ "table" ]
                BaseCard = None
            }
            Examples = []
        }

    /// The text the model reads for a view's result: the view's identity and
    /// the evaluation's shape, never a value.
    let summary (result: ViewResult) : string =
        sprintf
            "View '%s' version %s (pipeline %s, model %s). %s"
            result.View
            result.Version
            result.PipelineHash
            result.ModelHash
            (PipelineTool.summary result.Result)

    /// The evaluator a view's card is bound to.
    let evaluator (view: RegisteredView) : MethodEvaluator = {
        DefinitionHash = definitionHash view
        Checks = Map.ofList [ ViewTableCondition, fun call -> call.Slice.TableId = view.Definition.Table ]
        Asserts = []
        Evaluate =
            fun read call -> async {
                let arguments =
                    view.Definition.Parameters
                    |> List.choose (fun p -> call.Arguments.TryFind p.Name |> Option.map (fun v -> p, v))
                    |> List.map (fun (p, v) -> argumentCell p v |> Result.map (fun c -> p.Name, c))

                if arguments |> List.exists Result.isError then
                    return Error ArgumentCondition
                else
                    let rec readJoined acc tables = async {
                        match tables with
                        | [] -> return Ok(List.rev acc)
                        | table :: rest ->
                            match! read.Read table [] with
                            | Error _ -> return Error EvaluationCondition
                            | Ok slice -> return! readJoined ((table, slice) :: acc) rest
                    }

                    match! readJoined [] view.Joins with
                    | Error name -> return Error name
                    | Ok joined ->
                        let request = {
                            TableId = call.Slice.TableId
                            PeriodFrom = call.Slice.PeriodFrom
                            PeriodTo = call.Slice.PeriodTo
                            PathPrefix = call.Slice.SubjectPrefix
                            Metrics = call.Slice.Metrics
                            Pipeline = view.Definition.Pipeline
                        }

                        let bound = arguments |> List.choose Result.toOption |> Map.ofList

                        match evaluate view bound request read.Slice joined read.ReadAt with
                        | Error _ -> return Error EvaluationCondition
                        | Ok result ->
                            return
                                Ok {
                                    Result = {
                                        Table = result.Result.Table
                                        Rows = result.Result.Rows
                                        Columns = result.Result.Columns
                                        Withheld = result.Result.Withheld
                                        Facts = []
                                    }
                                    Summary = summary result
                                }
            }
    }

    /// One method binding per view, for the deployment's one
    /// `MethodRegistry.register` call beside its other cards.
    let bindings (views: RegisteredView list) : MethodBinding list =
        views |> List.map (fun v -> MethodTool.bind (card v) (evaluator v))

    // ── A series over a view ──────────────────────────────────────

    /// The result columns a view answers for a series to draw one of its
    /// columns: each row's subject, its path and its period.
    let seriesColumns: string list = [
        FactBrowseSlice.SubjectColumn
        FactBrowseSlice.PathColumn
        FactBrowseSlice.FromColumn
        FactBrowseSlice.ToColumn
    ]

    let private quoted (xs: string list) =
        if xs.IsEmpty then
            "none"
        else
            xs |> List.map (sprintf "'%s'") |> String.concat ", "

    /// The arguments a series names, bound to the view's parameters: a name
    /// the view does not declare, a required parameter left unnamed or an
    /// argument of the wrong type is refused by name.
    let seriesArguments
        (view: RegisteredView)
        (given: Map<string, FactViewArgument>)
        : Result<Map<string, Cell>, string> =
        let v = view.Definition
        let declared = v.Parameters |> List.map _.Name

        match
            given
            |> Map.toList
            |> List.map fst
            |> List.filter (fun n -> not (List.contains n declared))
        with
        | unknown :: _ ->
            Error(sprintf "View '%s' declares no parameter '%s'; it declares %s." v.Id unknown (quoted declared))
        | [] ->
            match
                v.Parameters
                |> List.tryFind (fun p -> p.Required && not (given.ContainsKey p.Name))
            with
            | Some p -> Error(sprintf "View '%s' needs the argument '%s'." v.Id p.Name)
            | None ->
                v.Parameters
                |> List.choose (fun p -> given.TryFind p.Name |> Option.map (fun a -> p, a))
                |> List.fold
                    (fun bound (p, a) ->
                        bound
                        |> Result.bind (fun m ->
                            argument p a
                            |> Result.map (fun c -> Map.add p.Name c m)
                            |> Result.mapError (sprintf "View '%s': %s." v.Id)))
                    (Ok Map.empty)

    /// Why a view cannot be drawn as `request` asks, before anything is read.
    let private seriesShape (view: RegisteredView) (request: FactSeriesQuery) : Result<unit, string> =
        let v = view.Definition
        let columns = v.Columns |> List.map _.Name

        if request.TableId <> v.Table then
            Error(sprintf "View '%s' reads table '%s'; the series names table '%s'." v.Id v.Table request.TableId)
        elif request.SubjectLevel.IsSome then
            Error(sprintf "View '%s' decides its own rows, so a series over it takes no subject level." v.Id)
        elif request.PeriodFrom >= request.PeriodTo then
            Error(FactBrowseApi.periodRangeRefusal request.PeriodFrom request.PeriodTo)
        elif not (List.contains request.Metric columns) then
            Error(sprintf "View '%s' answers no column '%s'; it answers %s." v.Id request.Metric (quoted columns))
        else
            match seriesColumns |> List.filter (fun c -> not (List.contains c columns)) with
            | [] -> Ok()
            | missing ->
                Error(
                    sprintf
                        "View '%s' cannot be drawn as a series: it answers no %s column (a series needs %s)."
                        v.Id
                        (quoted missing)
                        (quoted seriesColumns)
                )

    /// The series drawn from one view evaluation: one point per result row,
    /// ordered by subject path then period. The drawn column withheld marks
    /// every point withheld, with no value and no rendering; a null cell is a
    /// point with no value. The series declares no roll-up: the drawn column
    /// is the view's figure, which a pipeline may have averaged or divided,
    /// so the table metric's declaration does not follow it. Each value is
    /// shown by `render`. Pure.
    let private drawnSeries
        (request: FactSeriesQuery)
        (displayFormat: string)
        (render: decimal -> string)
        (result: ViewResult)
        : Result<FactSeries, string> =
        let cap = FactBrowseApi.clampSeriesPoints request.MaxPoints

        match ColumnCodec.decode result.Result.Table with
        | Error e -> Error("The view's result could not be decoded: " + ColumnCodec.errorString e)
        | Ok(Ref name) -> Error(sprintf "The view's result names a source '%s' rather than carrying its rows." name)
        | Ok(Embedded table) ->
            let cells =
                table.Columns
                |> List.map (fun c -> c.Name, Array.ofList (Column.toCells c))
                |> Map.ofList

            let rows = Table.rowCount table

            if rows > cap then
                Error(FactBrowseApi.seriesCapRefusal rows cap)
            else
                let at (column: string) (i: int) : Cell =
                    match cells.TryFind column with
                    | Some values -> values.[i]
                    | None -> Null

                let withheldColumn =
                    result.Result.Withheld |> List.tryFind (fun c -> c.Column = request.Metric)

                let withheld = withheldColumn.IsSome

                let points =
                    List.init rows (fun i ->
                        let value =
                            if withheld then
                                None
                            else
                                CellRead.number (at request.Metric i)

                        {
                            Subject = CellRead.text (at FactBrowseSlice.SubjectColumn i) |> Option.defaultValue ""
                            SubjectPath =
                                match CellRead.text (at FactBrowseSlice.PathColumn i) with
                                | None
                                | Some "" -> []
                                | Some path -> path.Split '>' |> List.ofArray
                            PeriodFrom = CellRead.instant (at FactBrowseSlice.FromColumn i)
                            PeriodTo = CellRead.instant (at FactBrowseSlice.ToColumn i)
                            PeriodLabel = CellRead.text (at FactBrowseSlice.LabelColumn i)
                            Value = value
                            Rendering = value |> Option.map render
                            FactId = ""
                            AsOf = result.Result.ReadAt
                            Freshness = ""
                            Withheld = withheld
                        })
                    |> List.sortBy (fun p -> p.SubjectPath, p.PeriodFrom, p.PeriodTo)

                Ok {
                    TableId = request.TableId
                    Metric = request.Metric
                    SubjectPrefix = request.SubjectPrefix
                    SubjectLevel = ""
                    PeriodFrom = request.PeriodFrom
                    PeriodTo = request.PeriodTo
                    DisplayFormat = displayFormat
                    RollUp = FactRollUp.Undeclared
                    Points = points
                    MaxPoints = cap
                    WithheldCount = if withheld then rows else 0
                    Withheld =
                        withheldColumn
                        |> Option.map (fun c ->
                            c.Withheld
                            |> List.map (fun w -> {
                                FactWithheldCount.PolicyRef = w.PolicyRef
                                Count = w.Count
                            }))
                        |> Option.defaultValue []
                    View =
                        Some {
                            ViewId = result.View
                            Version = result.Version
                            PipelineHash = result.PipelineHash
                            ModelHash = result.ModelHash
                        }
                    Grain = FactPeriodGrain.ofRequest request.Grain
                }

    /// `drawnSeries`, each value shown under `displayFormat` with no unit to read
    /// (`FactBrowseSlice.renderDerived`): a currency format shows the number
    /// and no symbol. A read through the browse shows the column as its
    /// registered metric renders, its currency included.
    let seriesOf (request: FactSeriesQuery) (displayFormat: string) (result: ViewResult) : Result<FactSeries, string> =
        drawnSeries request displayFormat (FactBrowseSlice.renderDerived displayFormat) result

    /// How the drawn column renders a value: as a Fact of `metric`, the
    /// registered metric of the column's name, renders (`FactRendering.renderFor`,
    /// its unit's currency included); with none, under `format` with no unit,
    /// and with no format verbatim, as a column nothing declares always read.
    let private renderingOf (metric: MetricDefinition option) (format: string) : decimal -> string =
        match metric with
        | Some definition ->
            fun d -> FactRendering.renderFor (Some definition) (FactValue.Scalar(DecimalText.ofDecimal d))
        | None -> FactBrowseSlice.renderDerived format

    /// What one read of a view answers: the pipeline it evaluated (the view's
    /// own with the arguments bound, or a series' cut of it), the primary
    /// slice it read, the evaluation, the drawn column's display format and
    /// how it renders a value.
    type private ViewRead = {
        Pipeline: Transform list
        Slice: FactSlice
        Result: ViewResult
        Format: string
        Render: decimal -> string
    }

    /// What a view reads of each table it reads, its own first and then each
    /// it joins, given each table's declared metrics and subject levels
    /// (`shapes`, in that order): per table, the metric columns it names and
    /// the metrics it ranks, for evaluating `pipeline`, the view's own
    /// (`view`, its arguments bound) or a cut of it, and whether the table is
    /// read for its rows only. `Ok` when the read is narrowed, `Error`
    /// carrying every metric when it is not. Pure; reads nothing.
    ///
    /// - **The outputs that decide**: every output column of the view, or
    ///   only `outputs` (the columns a series draws) when it names them.
    /// - **A metric is read** when a deciding output's lineage in `view`
    ///   reads one of its columns (the lineage `evaluate_pipeline` judges the
    ///   withheld marks and the fact ids by, which holds what decided its
    ///   rows), or when a step of `pipeline` names one of its columns, which
    ///   must then be present whether or not an output depends on it.
    /// - **A table none of whose metrics is read still reads its first**: a
    ///   slice's rows are its heads, and the table writer writes every column
    ///   of every row, so one column carries the table's rows. That read is
    ///   for its rows only (`FactViewTableRead.RowsOnly`): no deciding output
    ///   reads its value, so at a coarser grain it need not add up.
    /// - **A metric is ranked** only when a deciding output's lineage reads one
    ///   of its ranking columns: no other ranking position reaches an answer.
    /// - **The narrowing is kept only when it changes nothing the deciding
    ///   outputs can see**: `pipeline` must walk the narrowed slices to the
    ///   same deciding outputs over the same lineage as `view` walks every
    ///   metric. Otherwise every metric is read.
    let private narrowed
        (tableId: string)
        (view: Transform list)
        (pipeline: Transform list)
        (outputs: Set<string> option)
        (shapes: (string * string list * string list) list)
        : Result<(string list * string list * bool) list, (string list * string list * bool) list> =
        // A table's column as a lineage names it: the view's own unprefixed,
        // a joined table's under its id.
        let named (i: int) (table: string) (column: string) =
            if i = 0 then
                column
            else
                PipelineTool.joinedColumn table column

        let deciding (lineage: Map<string, Set<string>>) =
            match outputs with
            | None -> lineage
            | Some outputs -> lineage |> Map.filter (fun column _ -> outputs.Contains column)

        let lineageOver (pipeline: Transform list) (metricsAt: int -> string list) =
            let schemas =
                shapes
                |> List.mapi (fun i (table, _, levels) ->
                    FactBrowseSlice.buildWithLevels levels (metricsAt i) []
                    |> Result.toOption
                    |> Option.map (fun t -> table, t.Schema))

            match schemas with
            | Some(_, own) :: joined when List.forall Option.isSome joined ->
                PipelineTool.lineageJoined tableId own (joined |> List.choose id |> Map.ofList) pipeline
                |> Result.toOption
                |> Option.map deciding
            | _ -> None

        let every = shapes |> List.map (fun (_, metrics, _) -> metrics)

        let rankedIn (read: Set<string>) =
            shapes
            |> List.mapi (fun i (table, metrics, _) ->
                metrics
                |> List.filter (fun m ->
                    [ "rank_desc"; "rank_asc" ]
                    |> List.exists (fun part -> read.Contains(named i table (FactBrowseSlice.metricColumn m part)))))

        let whole (ranked: string list list) =
            List.map2 (fun metrics ranked -> metrics, ranked, false) every ranked

        match lineageOver view (fun i -> every[i]), PipelineTool.namesRead pipeline with
        | None, _ -> Error(whole (List.map (fun _ -> []) every))
        | Some full, names ->
            let read = full |> Map.values |> Set.unionMany
            let ranked = rankedIn read
            let names = names |> Result.defaultValue []

            let byName (metric: string) =
                names
                |> List.exists (fun n -> n = metric || n.StartsWith(metric + "/", StringComparison.Ordinal))

            let chosen =
                shapes
                |> List.mapi (fun i (table, metrics, _) ->
                    match
                        metrics
                        |> List.filter (fun m -> PipelineTool.readsMetric (named i table m) read || byName m)
                    with
                    | [] -> List.truncate 1 metrics, true
                    | read -> read, false)

            if lineageOver pipeline (fun i -> fst chosen[i]) = Some full then
                Ok(List.map2 (fun (metrics, rowsOnly) ranked -> metrics, ranked, rowsOnly) chosen ranked)
            else
                Error(whole ranked)

    /// The view a view-sourced request names, over `views`: found by id, its
    /// arguments bound, its own table and every table it joins read through
    /// `read` over the request's period range and subject prefix, and
    /// evaluated as the view's own tool evaluates it (`evaluate`). With the
    /// tables' declared `shape`, each read names only the metrics the view
    /// reads and ranks only those whose ranking it reads (`narrowed`);
    /// without it, or when a table has none, every read names every metric.
    /// When `drawn`, the pipeline is first cut to the columns the series
    /// draws (`PipelineTool.cutTo`: the request's column, the row's subject,
    /// path, period and label), and each read names only what those columns
    /// read; when that narrowing is not kept, the view is read whole. With
    /// `readLeading`, the view's own table is read through it, given the
    /// subject depth of the pipeline's leading roll-up or why it has none
    /// (`PipelineTool.leadingRollUp`), so the store's grouped result may
    /// answer the roll-up. The drawn column renders as the metric `metric`
    /// answers for its name renders, when it answers one. Refusals name what
    /// to repair.
    let private readView
        (drawn: bool)
        (views: RegisteredView list)
        (metric: string -> MetricDefinition option)
        (shape: (string -> Result<FactSliceMetric list * string list, string>) option)
        (read: FactViewTableRead -> Async<Result<FactSlice, string>>)
        (readLeading: (FactViewTableRead -> Result<int, string> -> Async<Result<FactSlice, string>>) option)
        (readAt: DateTime)
        (request: FactSeriesQuery)
        (source: FactSeriesViewSource)
        : Async<Result<ViewRead, ViewCitationRefusal>> =
        async {
            match views |> List.tryFind (fun v -> v.Definition.Id = source.ViewId) with
            | None -> return Error(ViewCitationRefusal.UndeclaredView(source.ViewId, views |> List.map _.Definition.Id))
            | Some view ->
                let id = view.Definition.Id

                match
                    seriesShape view request
                    |> Result.mapError (fun reason -> ViewCitationRefusal.ReadRefused(id, reason))
                    |> Result.bind (fun () ->
                        seriesArguments view source.Arguments
                        |> Result.mapError (fun reason -> ViewCitationRefusal.ArgumentsNotTaken(id, reason)))
                with
                | Error refusal -> return Error refusal
                | Ok arguments ->
                    let bound = Transform.substitute arguments view.Pipeline
                    let tables = view.Definition.Table :: view.Joins
                    let grain = FactPeriodGrain.ofRequest request.Grain

                    let sliceOf (table: string) (metrics: string list) : FactSliceQuery = {
                        TableId = table
                        PeriodFrom = request.PeriodFrom
                        PeriodTo = request.PeriodTo
                        SubjectPrefix = request.SubjectPrefix
                        Metrics = metrics
                    }

                    let shapes =
                        shape
                        |> Option.bind (fun shapeOf ->
                            let answered = tables |> List.map shapeOf

                            if List.forall Result.isOk answered then
                                Some(answered |> List.choose Result.toOption)
                            else
                                None)

                    let pipeline, reads, leading =
                        match shapes with
                        | Some shapes ->
                            let shapes =
                                List.zip tables shapes
                                |> List.map (fun (table, (metrics, levels)) ->
                                    table, metrics |> List.map _.Metric, levels)

                            let narrowedTo (pipeline: Transform list) (outputs: Set<string> option) =
                                narrowed view.Definition.Table bound pipeline outputs shapes

                            let columns = request.Metric :: FactBrowseSlice.LabelColumn :: seriesColumns

                            let cut =
                                if drawn then
                                    PipelineTool.cutTo columns view.Joins bound
                                    |> Result.toOption
                                    |> Option.bind (fun cut ->
                                        narrowedTo cut (Some(Set.ofList columns))
                                        |> Result.toOption
                                        |> Option.map (fun reads -> cut, reads))
                                else
                                    None

                            let pipeline, reads =
                                match cut with
                                | Some(cut, reads) -> cut, reads
                                | None ->
                                    match narrowedTo bound None with
                                    | Ok reads
                                    | Error reads -> bound, reads

                            let leading =
                                match shapes, reads with
                                | (_, _, levels) :: _, (metrics, _, _) :: _ ->
                                    Some(PipelineTool.leadingRollUp levels metrics grain pipeline)
                                | _ -> None

                            pipeline,
                            List.map2
                                (fun table (metrics, ranked, rowsOnly) -> {
                                    Slice = sliceOf table metrics
                                    Ranked = ranked
                                    Grain = grain
                                    RowsOnly = rowsOnly
                                })
                                tables
                                reads,
                            leading
                        | None ->
                            bound,
                            tables
                            |> List.map (fun table -> {
                                Slice = sliceOf table []
                                Ranked = []
                                Grain = grain
                                RowsOnly = false
                            }),
                            None

                    // The view's own table, first, through `readLeading` where
                    // it is given and the leading roll-up was planned.
                    let readFirst (r: FactViewTableRead) =
                        match readLeading, leading with
                        | Some readLeading, Some leading -> readLeading r leading
                        | _ -> read r

                    let rec readAll acc reads = async {
                        match reads with
                        | [] -> return Ok(List.rev acc)
                        | (r: FactViewTableRead) :: rest ->
                            match! (if List.isEmpty acc then readFirst r else read r) with
                            | Error reason -> return Error(ViewCitationRefusal.ReadRefused(id, reason))
                            | Ok slice -> return! readAll ((r.Slice.TableId, slice) :: acc) rest
                    }

                    match! readAll [] reads with
                    | Error refusal -> return Error refusal
                    | Ok [] ->
                        return
                            Error(ViewCitationRefusal.ReadRefused(id, sprintf "View '%s': its table was not read." id))
                    | Ok((_, slice) :: joined) ->
                        let pipelineRequest = {
                            TableId = view.Definition.Table
                            PeriodFrom = request.PeriodFrom
                            PeriodTo = request.PeriodTo
                            PathPrefix = request.SubjectPrefix
                            Metrics = []
                            Pipeline = view.Definition.Pipeline
                        }

                        // The drawn column's format is its registered metric's,
                        // or else its table metric's, as declared, whether or
                        // not the read named the metric.
                        let declared =
                            match shapes with
                            | Some((metrics, _) :: _) -> metrics
                            | _ -> slice.Metrics

                        let definition = metric request.Metric

                        let format =
                            match definition with
                            | Some d -> DisplayFormatText.ofFormat d.DisplayFormat
                            | None ->
                                declared
                                |> List.tryFind (fun m -> m.Metric = request.Metric)
                                |> Option.map _.DisplayFormat
                                |> Option.defaultValue ""

                        match evaluateBound view pipeline pipelineRequest slice joined readAt with
                        | Error refusal ->
                            return Error(ViewCitationRefusal.ReadRefused(id, PipelineRefusal.describe refusal))
                        | Ok result ->
                            return
                                Ok {
                                    Pipeline = pipeline
                                    Slice = slice
                                    Result = result
                                    Format = format
                                    Render = renderingOf definition format
                                }
        }

    let private seriesWith
        (views: RegisteredView list)
        (metric: string -> MetricDefinition option)
        (shape: (string -> Result<FactSliceMetric list * string list, string>) option)
        (read: FactViewTableRead -> Async<Result<FactSlice, string>>)
        (readLeading: (FactViewTableRead -> Result<int, string> -> Async<Result<FactSlice, string>>) option)
        (readAt: DateTime)
        (request: FactSeriesQuery)
        (source: FactSeriesViewSource)
        : Async<Result<FactSeries, string>> =
        async {
            match! readView true views metric shape read readLeading readAt request source with
            | Ok read -> return drawnSeries request read.Format read.Render read.Result
            | Error(ViewCitationRefusal.UndeclaredView(view, declared)) ->
                return Error(sprintf "No view '%s' is registered; the registered views are %s." view (quoted declared))
            | Error(ViewCitationRefusal.ArgumentsNotTaken(_, reason))
            | Error(ViewCitationRefusal.ReadRefused(_, reason)) -> return Error reason
            | Error refusal -> return Error(ViewCitation.describe refusal)
        }

    /// The series a view-sourced request asks for, over `views`: the view
    /// read as `readView` reads it, every table read whole through
    /// `readSlice`, and drawn by `seriesOf`. Refusals name what to repair. A
    /// slice carries its table's own periods, so a request at a coarser grain
    /// is refused by name. The browse reads a registered view through
    /// `seriesReader`, which reads only what the view reads, at any grain.
    let series
        (views: RegisteredView list)
        (readSlice: FactSliceQuery -> Async<Result<FactSlice, string>>)
        (readAt: DateTime)
        (request: FactSeriesQuery)
        (source: FactSeriesViewSource)
        : Async<Result<FactSeries, string>> =
        match FactPeriodGrain.ofRequest request.Grain with
        | FactPeriodGrain.Native ->
            seriesWith views (fun _ -> None) None (fun r -> readSlice r.Slice) None readAt request source
        | grain ->
            async.Return(
                Error(
                    sprintf
                        "View '%s' is read here through a slice, which carries its table's own periods, so it cannot be read at the period grain '%s'."
                        source.ViewId
                        grain
                )
            )

    /// What a registered view reads, known before anything is read: the
    /// check a page makes of a view it draws, so it may draw one only where
    /// it may read every table the view reads. `seriesReader` offers it.
    ///
    /// GP 12 audit: identity by value, no state between calls; synchronous
    /// because it reads nothing but the views registered at composition.
    type IFactViewReads =
        /// The tables the view `source` names reads to answer `request` (its
        /// own first, then each it joins), or the refusal naming what to
        /// repair: no such view, arguments it does not take, a column it does
        /// not answer or a series it cannot draw. Reads nothing.
        abstract TablesRead: request: FactSeriesQuery * source: FactSeriesViewSource -> Result<string list, string>

    /// `IFactViewReads.TablesRead` over `views`: the checks the read makes
    /// before it reads, in its order, and the tables it would then read.
    let tablesRead
        (views: RegisteredView list)
        (request: FactSeriesQuery)
        (source: FactSeriesViewSource)
        : Result<string list, string> =
        match views |> List.tryFind (fun v -> v.Definition.Id = source.ViewId) with
        | None ->
            Error(
                sprintf
                    "No view '%s' is registered; the registered views are %s."
                    source.ViewId
                    (quoted (views |> List.map _.Definition.Id))
            )
        | Some view ->
            seriesShape view request
            |> Result.bind (fun () -> seriesArguments view source.Arguments)
            |> Result.map (fun _ -> view.Definition.Table :: view.Joins)

    /// The reader the fact browse resolves view-sourced series through, over
    /// the registered views. It answers `IFactViewReads` too, and reads each
    /// table through the browse's view-input read, naming only what the view
    /// reads, when the browse offers it.
    let seriesReader (views: RegisteredView list) : IFactViewSeriesReader =
        { new IFactViewSeriesReader with
            member _.ReadSeries(readSlice, readAt, request, source) =
                series views readSlice readAt request source
          interface IFactViewReads with
              member _.TablesRead(request, source) = tablesRead views request source
          interface IFactViewInputSeriesReader with
              member _.ReadSeriesFrom(inputs, readAt, request, source) =
                  seriesWith
                      views
                      inputs.Metric
                      (Some inputs.Shape)
                      inputs.Read
                      (Some inputs.ReadLeading)
                      readAt
                      request
                      source
        }

    /// **Adds** the series reader over `views` (`registerOrRefuse`'s views), so
    /// `QuerySeries` reads a registered view for every caller, and a page's
    /// chart and an answer draw one number through one evaluation and one
    /// gate. With no fact store composed, or no view, it changes nothing; a
    /// second reader is refused.
    let withSeries (views: RegisteredView list) (app: ServerApp) : ServerApp =
        match app.Config.Stores.FactStore with
        | FeatureMode.Disabled -> app
        | FeatureMode.Enabled when views.IsEmpty -> app
        | FeatureMode.Enabled ->
            ServerApp.addContribution
                (Contribution.service (ComponentId.forCompanionSlot "ToolUp.Facts") (fun s ->
                    if s |> Seq.exists (fun d -> d.ServiceType = typeof<IFactViewSeriesReader>) then
                        ServiceComposition.refuse (
                            CompositionRefusal.InvalidDeclaration(
                                "ViewRegistry.withSeries",
                                "a view series reader is already registered; register every view in one ViewRegistry.withSeries call"
                            )
                        )
                    else
                        s.AddSingleton<IFactViewSeriesReader>(seriesReader views)))
                app

    // ── A view figure a narrative cites ───────────────────────────

    let private escape (text: string) : string = Uri.EscapeDataString text

    let private typedText (value: FactViewArgument) : string =
        match value with
        | FactViewArgument.Text s -> "s:" + s
        | FactViewArgument.Integer n -> "i:" + n.ToString(Globalization.CultureInfo.InvariantCulture)
        | FactViewArgument.Decimal d -> "d:" + d.ToString(Globalization.CultureInfo.InvariantCulture)
        | FactViewArgument.Boolean b -> if b then "b:true" else "b:false"

    /// `name=<type>:<value>`, as a certificate lists the arguments.
    let private argumentText (name: string, value: FactViewArgument) : string = name + "=" + typedText value

    let private argumentOf (text: string) : (string * FactViewArgument) option =
        match text.IndexOf '=' with
        | i when i > 0 && text.Length > i + 2 && text[i + 2] = ':' ->
            let name, kind, value = text.Substring(0, i), text[i + 1], text.Substring(i + 3)
            let invariant = Globalization.CultureInfo.InvariantCulture

            match kind with
            | 's' -> Some(name, FactViewArgument.Text value)
            | 'i' ->
                match Int32.TryParse(value, Globalization.NumberStyles.AllowLeadingSign, invariant) with
                | true, n -> Some(name, FactViewArgument.Integer n)
                | _ -> None
            | 'd' ->
                match Decimal.TryParse(value, Globalization.NumberStyles.Number, invariant) with
                | true, d -> Some(name, FactViewArgument.Decimal d)
                | _ -> None
            | 'b' when value = "true" -> Some(name, FactViewArgument.Boolean true)
            | 'b' when value = "false" -> Some(name, FactViewArgument.Boolean false)
            | _ -> None
        | _ -> None

    let private instantOf (text: string) : DateTime option =
        let styles =
            Globalization.DateTimeStyles.AdjustToUniversal
            ||| Globalization.DateTimeStyles.AssumeUniversal

        match DateTime.TryParseExact(text, "yyyy-MM-dd", Globalization.CultureInfo.InvariantCulture, styles) with
        | true, t -> Some t
        | _ ->
            match DateTime.TryParse(text, Globalization.CultureInfo.InvariantCulture, styles) with
            | true, t -> Some t
            | _ -> None

    let private pathText (path: string list) : string = String.Join(">", path)

    let private pathOf (text: string) : string list =
        if text = "" then [] else text.Split '>' |> List.ofArray

    /// A cited view point, as its reference names it.
    type private CitedPoint = {
        View: string
        Version: string
        Source: FactSeriesViewSource
        Request: FactSeriesQuery
        Subject: string list
        PeriodFrom: DateTime
        PeriodTo: DateTime
    }

    /// The reference id (the part after `view:`) naming `point` of `series`,
    /// read through the view `source` names:
    /// `<view>@<version>/<column>/<read subject>/<read from>/<read to>/<subject>/<from>/<to>[/<name>=<type>:<value>]…`,
    /// each segment escaped, the arguments ordered by name.
    let private referenceId
        (series: FactSeries)
        (identity: FactSeriesViewIdentity)
        (source: FactSeriesViewSource)
        (point: FactSeriesPoint)
        =
        [
            escape identity.ViewId + "@" + escape identity.Version
            escape series.Metric
            escape (pathText series.SubjectPrefix)
            ViewCitation.instant series.PeriodFrom
            ViewCitation.instant series.PeriodTo
            escape (pathText point.SubjectPath)
            ViewCitation.instant point.PeriodFrom
            ViewCitation.instant point.PeriodTo
            yield!
                source.Arguments
                |> Map.toList
                |> List.map (fun (name, value) -> escape name + "=" + escape (typedText value))
        ]
        |> String.concat "/"

    /// The `view:` reference a narrative cites `point` of `series` by: the
    /// series a page draws through the view `source` names (`QuerySeries`
    /// with `FactSeriesQuery.View`), and the point on it. A withheld point,
    /// a point with no number, a bucket of a series read at a coarser period
    /// grain and a series not drawn from a view are never citable, and are
    /// refused by name.
    let citationOf
        (series: FactSeries)
        (source: FactSeriesViewSource)
        (point: FactSeriesPoint)
        : Result<string, string> =
        match series.View with
        | None -> Error(sprintf "The series reads table '%s', not a view; cite its facts by id." series.TableId)
        | Some identity when identity.ViewId <> source.ViewId ->
            Error(sprintf "The series was drawn from view '%s', not '%s'." identity.ViewId source.ViewId)
        | Some _ when series.Grain <> FactPeriodGrain.Native ->
            Error(
                sprintf
                    "The series was read at the period grain '%s', and a bucket's figure is not citable: cite the series at its table's own periods."
                    series.Grain
            )
        | Some _ when point.Withheld ->
            Error(sprintf "The point for '%s' is withheld, and a withheld point is never citable." point.Subject)
        | Some _ when point.Value.IsNone -> Error(sprintf "The point for '%s' holds no number to cite." point.Subject)
        | Some identity -> Ok(ViewCitation.ReferenceKind + ":" + referenceId series identity source point)

    let private parseReference (referenceId: string) : CitedPoint option =
        let parts =
            referenceId.Split '/' |> Array.map Uri.UnescapeDataString |> List.ofArray

        // The view id and its version are escaped apart, so the `@` between
        // them is the only one left in the segment.
        let head = referenceId.Split('/')[0]

        match head.Split '@', parts with
        | [| view; version |], _ :: column :: prefix :: readFrom :: readTo :: subject :: from :: until :: arguments ->
            let arguments = arguments |> List.map argumentOf

            match instantOf readFrom, instantOf readTo, instantOf from, instantOf until with
            | Some readFrom, Some readTo, Some from, Some until when arguments |> List.forall Option.isSome ->
                let view = Uri.UnescapeDataString view

                let source = {
                    ViewId = view
                    Arguments = arguments |> List.choose id |> Map.ofList
                }

                Some {
                    View = view
                    Version = Uri.UnescapeDataString version
                    Source = source
                    Request = {
                        TableId = ""
                        Metric = column
                        SubjectPrefix = pathOf prefix
                        SubjectLevel = None
                        PeriodFrom = readFrom
                        PeriodTo = readTo
                        MaxPoints = FactBrowseApi.MaxSeriesPoints
                        View = Some source
                        Grain = None
                    }
                    Subject = pathOf subject
                    PeriodFrom = from
                    PeriodTo = until
                }
            | _ -> None
        | _ -> None

    /// True when a slice column's value depends on other rows: the row
    /// position and the ranking positions.
    let private crossRow (column: string) : bool =
        column = FactBrowseSlice.RowColumn
        || column.EndsWith("/rank_desc", StringComparison.Ordinal)
        || column.EndsWith("/rank_asc", StringComparison.Ordinal)

    /// The slice identity columns each output column copies, when every step
    /// keeps a result row the image of one point's slice rows: a filter, a
    /// sort, a distinct, a definition, a projection or a derivation, and a
    /// grouping whose keys copy the subject (or its path) and both period
    /// bounds. Any other step combines rows, and answers `None`.
    let private pointCopies (pipeline: Transform list) : Map<string, string> option =
        let identity = [
            FactBrowseSlice.SubjectColumn
            FactBrowseSlice.PathColumn
            FactBrowseSlice.FromColumn
            FactBrowseSlice.ToColumn
        ]

        let step (copies: Map<string, string> option) (transform: Transform) =
            copies
            |> Option.bind (fun c ->
                match transform with
                | Filter _
                | Sort _
                | Distinct
                | Define _ -> Some c
                | Project pairs ->
                    Some(
                        pairs
                        |> List.choose (fun (from, out) -> c.TryFind from |> Option.map (fun s -> out, s))
                        |> Map.ofList
                    )
                | Derive(name, Col from) when c.ContainsKey from -> Some(c.Add(name, c[from]))
                | Derive(name, _) -> Some(c.Remove name)
                | GroupBy(keys, _) ->
                    let kept =
                        keys
                        |> List.choose (fun k -> c.TryFind k |> Option.map (fun s -> k, s))
                        |> Map.ofList

                    let roles = kept |> Map.toList |> List.map snd |> Set.ofList

                    if
                        (roles.Contains FactBrowseSlice.SubjectColumn
                         || roles.Contains FactBrowseSlice.PathColumn)
                        && roles.Contains FactBrowseSlice.FromColumn
                        && roles.Contains FactBrowseSlice.ToColumn
                    then
                        Some kept
                    else
                        None
                | _ -> None)

        pipeline
        |> List.fold step (Some(identity |> List.map (fun c -> c, c) |> Map.ofList))

    /// The slice table `read` evaluated, and the rows of it at `subject` over
    /// [`from`, `until`).
    let private sliceRowsAt (read: ViewRead) (subject: string list) (from: DateTime) (until: DateTime) =
        FactBrowseSlice.decode read.Slice
        |> Result.toOption
        |> Option.map (fun source ->
            let paths =
                PipelineTool.cellsOf FactBrowseSlice.PathColumn source
                |> List.map (CellRead.text >> Option.defaultValue "")
                |> Array.ofList

            let froms =
                PipelineTool.cellsOf FactBrowseSlice.FromColumn source
                |> List.map CellRead.instant
                |> Array.ofList

            let tos =
                PipelineTool.cellsOf FactBrowseSlice.ToColumn source
                |> List.map CellRead.instant
                |> Array.ofList

            source,
            [ 0 .. paths.Length - 1 ]
            |> List.filter (fun i -> paths[i] = pathText subject && froms[i] = from && tos[i] = until))

    /// The cells of `metric`'s `field` in `source` at `rows`.
    let private cellsAt (source: Table) (metric: string) (field: string) (rows: int list) =
        let cells =
            PipelineTool.cellsOf (FactBrowseSlice.metricColumn metric field) source
            |> Array.ofList

        rows |> List.map (fun i -> cells[i])

    /// The policy that withheld a fact at `subject` over [`from`, `until`)
    /// from the read, when the read held one there: the point a view drops
    /// because the reader may not see a fact it reads is withheld, never
    /// "no such point". The read holds the metrics the view reads
    /// (`narrowed`): a withheld fact of a metric it does not read is never
    /// why a point is missing.
    let private withheldAt (read: ViewRead) (subject: string list) (from: DateTime) (until: DateTime) =
        sliceRowsAt read subject from until
        |> Option.bind (fun (source, rows) ->
            read.Slice.Metrics
            |> List.tryPick (fun m -> cellsAt source m.Metric "withheld" rows |> List.tryPick CellRead.text))

    /// The published facts behind the point at `subject` over
    /// [`from`, `until`) of the drawn `column`, and whether they are the
    /// point's own. When the view keeps each result row the image of one
    /// point's slice rows, and the column reads no row position or ranking,
    /// they are the admitted facts of the metrics the column's lineage reads
    /// in exactly those rows: one fact for a point over a single fact.
    /// Otherwise they are every fact the read's lineage read
    /// (`PipelineToolResult.FactIds`), a superset and never a subset.
    let private factsBehind
        (read: ViewRead)
        (column: string)
        (subject: string list)
        (from: DateTime)
        (until: DateTime)
        : string list * int * bool =
        let wholeRead () =
            read.Result.Result.FactIds, read.Result.Result.FactIdCount, false

        let identityCopied (copies: Map<string, string>) =
            copies.TryFind FactBrowseSlice.PathColumn = Some FactBrowseSlice.PathColumn
            && copies.TryFind FactBrowseSlice.FromColumn = Some FactBrowseSlice.FromColumn
            && copies.TryFind FactBrowseSlice.ToColumn = Some FactBrowseSlice.ToColumn

        match pointCopies read.Pipeline, sliceRowsAt read subject from until with
        | Some copies, Some(source, rows) when identityCopied copies ->
            match PipelineTool.lineageOf source.Schema read.Pipeline with
            | Error _ -> wholeRead ()
            | Ok lineage ->
                let reads =
                    lineage.TryFind column
                    |> Option.defaultValue (source.Schema |> List.map _.Name |> Set.ofList)

                if reads |> Set.exists crossRow then
                    wholeRead ()
                else
                    let facts =
                        read.Slice.Metrics
                        |> List.filter (fun m -> PipelineTool.readsMetric m.Metric reads)
                        |> List.collect (fun m ->
                            List.zip (cellsAt source m.Metric "fact_id" rows) (cellsAt source m.Metric "withheld" rows)
                            |> List.choose CellRead.textWhereNull)
                        |> List.distinct

                    facts, List.length facts, true
        | _ -> wholeRead ()

    /// A `view:` reference id read again over `views`, every table read
    /// through `read` at `readAt` as `readView` reads it: the point it names
    /// on the series its read draws, compared as `QuerySeries` draws it, with
    /// the facts behind it. Pure over `read`.
    let private recheckWith
        (views: RegisteredView list)
        (metric: string -> MetricDefinition option)
        (shape: (string -> Result<FactSliceMetric list * string list, string>) option)
        (read: FactViewTableRead -> Async<Result<FactSlice, string>>)
        (readAt: DateTime)
        (referenceId: string)
        : Async<ViewCitationCheck> =
        async {
            let reference = ViewCitation.ReferenceKind + ":" + referenceId

            match parseReference referenceId with
            | None -> return ViewCitationRefused(ViewCitationRefusal.MalformedReference reference)
            | Some cited ->
                match views |> List.tryFind (fun v -> v.Definition.Id = cited.View) with
                | None ->
                    return
                        ViewCitationRefused(
                            ViewCitationRefusal.UndeclaredView(cited.View, views |> List.map _.Definition.Id)
                        )
                | Some view when view.Definition.Version <> cited.Version ->
                    return ViewCitationMoved view.Definition.Version
                | Some view ->
                    let request = {
                        cited.Request with
                            TableId = view.Definition.Table
                    }

                    match! readView false views metric shape read None readAt request cited.Source with
                    | Error refusal -> return ViewCitationRefused refusal
                    | Ok read ->
                        let period =
                            sprintf
                                "%s..%s"
                                (ViewCitation.instant cited.PeriodFrom)
                                (ViewCitation.instant cited.PeriodTo)

                        let subject = pathText cited.Subject

                        match drawnSeries request read.Format read.Render read.Result with
                        | Error reason ->
                            return ViewCitationRefused(ViewCitationRefusal.ReadRefused(view.Definition.Id, reason))
                        | Ok series ->
                            match
                                series.Points
                                |> List.tryFind (fun p ->
                                    p.SubjectPath = cited.Subject
                                    && p.PeriodFrom = cited.PeriodFrom
                                    && p.PeriodTo = cited.PeriodTo)
                            with
                            | None ->
                                match withheldAt read cited.Subject cited.PeriodFrom cited.PeriodTo with
                                | Some policyRef -> return ViewCitationWithheld policyRef
                                | None ->
                                    return
                                        ViewCitationRefused(
                                            ViewCitationRefusal.NoSuchPoint(view.Definition.Id, subject, period)
                                        )
                            | Some point when point.Withheld ->
                                return
                                    ViewCitationWithheld(
                                        series.Withheld
                                        |> List.tryHead
                                        |> Option.map _.PolicyRef
                                        |> Option.defaultValue "withheld"
                                    )
                            | Some point ->
                                match point.Value, point.Rendering with
                                | Some value, Some rendering ->
                                    let inputs, count, local =
                                        factsBehind read request.Metric cited.Subject cited.PeriodFrom cited.PeriodTo

                                    return
                                        ViewCitationHolds {
                                            Reference = reference
                                            View = Option.get series.View
                                            Column = request.Metric
                                            Arguments = cited.Source.Arguments |> Map.toList |> List.map argumentText
                                            ReadPrefix = request.SubjectPrefix
                                            ReadFrom = request.PeriodFrom
                                            ReadTo = request.PeriodTo
                                            Subject = cited.Subject
                                            PeriodFrom = cited.PeriodFrom
                                            PeriodTo = cited.PeriodTo
                                            Value = value
                                            Rendering = rendering
                                            PercentAsFraction =
                                                read.Format.StartsWith("P", StringComparison.OrdinalIgnoreCase)
                                                || read.Format.Contains "%"
                                            Inputs = inputs
                                            InputCount = count
                                            PointLocal = local
                                        }
                                | _ ->
                                    return
                                        ViewCitationRefused(
                                            ViewCitationRefusal.PointWithoutValue(view.Definition.Id, subject, period)
                                        )
        }

    /// A `view:` reference id read again over `views`, every table read whole
    /// through `readSlice` at `readAt`: the point it names on the series its
    /// read draws, compared as `QuerySeries` draws it, with the facts behind
    /// it. Pure over `readSlice`. The reference kind (`citations`) reads only
    /// what the view reads.
    let recheck
        (views: RegisteredView list)
        (readSlice: FactSliceQuery -> Async<Result<FactSlice, string>>)
        (readAt: DateTime)
        (referenceId: string)
        : Async<ViewCitationCheck> =
        recheckWith views (fun _ -> None) None (fun r -> readSlice r.Slice) readAt referenceId

    /// What a re-read `view:` reference resolves to for a reader that compares
    /// figures (the chat answer gate): a point that holds is current, as the
    /// page renders it and with its value; a withheld one names its policy and
    /// never its value; a moved view is superseded; a refused one resolves
    /// nothing.
    let private resolution (check: ViewCitationCheck) : CitableReferenceResolution =
        match check with
        | ViewCitationHolds record -> CitableReferenceCurrent([ record.Rendering ], Some record.Value)
        | ViewCitationWithheld policyRef -> CitableReferenceWithheld policyRef
        | ViewCitationMoved _ -> CitableReferenceSuperseded None
        | ViewCitationRefused _ -> CitableReferenceUnresolved

    /// The `view:` reference kind over `views`, reading through `deps` for the
    /// narrative's reader: every table read by the fact browse's view-input
    /// read (`FactBrowseHandler.viewInputs`), naming only what the view reads,
    /// with its disclosure gate asked at the narrative's surface, so a point
    /// the reader may not see there is withheld, never stated. A reader
    /// holding a resolved scope (the chat answer gate, for the references a
    /// turn's tools returned) asks its scoped face, which is the same re-read
    /// at the surface it names.
    let citations (views: RegisteredView list) (deps: FactBrowseHandler.FactBrowseDeps) : IViewCitationKind =
        let recheckFor scope principal surface referenceId =
            let gated = {
                deps with
                    Gate = FactBrowseHandler.atSurface surface deps.Gate
            }

            let inputs = FactBrowseHandler.viewInputs gated scope principal
            recheckWith views inputs.Metric (Some inputs.Shape) inputs.Read (deps.Clock()) referenceId

        { new IViewCitationKind with
            member _.Recheck(scope, principal, surface, referenceId) =
                recheckFor scope principal surface referenceId
          interface ICitableReferenceKind with
              member _.Kind = ViewCitation.ReferenceKind

              member _.Resolve(_, _, _) = async { return CitableReferenceUnresolved }
          interface IScopedCitableReferenceKind with
              member _.ResolveIn(scope, principal, surface, referenceId) = async {
                  let! check = recheckFor scope principal surface referenceId
                  return resolution check
              }
        }

    /// `Some` service when the container held one.
    let private held<'T> (service: obj) : 'T option =
        match service with
        | :? 'T as found -> Some found
        | _ -> None

    /// **Adds** the `view:` reference kind over `views` (`registerOrRefuse`'s
    /// views), so a grounded narrative may cite a figure read through a
    /// declared view and the grounding gate reads it again for the narrative's
    /// reader. With no fact store composed, or no view, it changes nothing; a
    /// second `view` kind is refused.
    let withCitations (views: RegisteredView list) (app: ServerApp) : ServerApp =
        match app.Config.Stores.FactStore with
        | FeatureMode.Disabled -> app
        | FeatureMode.Enabled when views.IsEmpty -> app
        | FeatureMode.Enabled ->
            ServerApp.addContribution
                (Contribution.service (ComponentId.forCompanionSlot "ToolUp.Facts") (fun s ->
                    if s |> Seq.exists (fun d -> d.ServiceType = typeof<IViewCitationKind>) then
                        ServiceComposition.refuse (
                            CompositionRefusal.InvalidDeclaration(
                                "ViewRegistry.withCitations",
                                "a view reference kind is already registered; register every view in one ViewRegistry.withCitations call"
                            )
                        )
                    else
                        s
                            .AddSingleton<IViewCitationKind>(fun (sp: IServiceProvider) ->
                                // The fact browse's dependencies as the
                                // composition holds them.
                                let deps: FactBrowseHandler.FactBrowseDeps = {
                                    Tables =
                                        held<IFactTableRegistry> (sp.GetService typeof<IFactTableRegistry>)
                                        |> Option.defaultValue FactTableRegistry.empty
                                    Writer = held<IFactTableWriter> (sp.GetService typeof<IFactTableWriter>)
                                    Store = sp.GetRequiredService<IFactStore>()
                                    Gate =
                                        match
                                            held<IHeldFactDisclosureGate> (
                                                sp.GetService typeof<IHeldFactDisclosureGate>
                                            )
                                        with
                                        | Some gate -> gate
                                        | None ->
                                            FactDisclosureGate.held (
                                                sp.GetRequiredService<VectorKnowledgeTypes.IFactDisclosureGate>()
                                            )
                                    Registry = held<IMetricRegistry> (sp.GetService typeof<IMetricRegistry>)
                                    Clock = fun () -> DateTime.UtcNow
                                    Views = held<IFactViewSeriesReader> (sp.GetService typeof<IFactViewSeriesReader>)
                                }

                                citations views deps)
                            .AddSingleton<ICitableReferenceKind>(fun (sp: IServiceProvider) ->
                                sp.GetRequiredService<IViewCitationKind>() :> ICitableReferenceKind)))
                app