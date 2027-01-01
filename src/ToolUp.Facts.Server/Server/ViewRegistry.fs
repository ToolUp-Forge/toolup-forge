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

    /// One walk of a view's pipeline over its slices, `evaluateBound`'s shape.
    type internal ViewEvaluation =
        RegisteredView
            -> Transform list
            -> PipelineToolRequest
            -> FactSlice
            -> (string * FactSlice) list
            -> DateTime
            -> Result<ViewResult, ToolUp.Facts.PipelineRefusal>

    /// `evaluate` over `pipeline`, the view's own with its arguments bound or
    /// a cut of it (`PipelineTool.cutTo`): the result keeps the view's
    /// identity. Pure.
    let internal evaluateBound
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

    let private columnNames (view: RegisteredView) : string list =
        view.Definition.Columns |> List.map _.Name

    /// Why a view answers no column `metric`, or `None` when it answers it.
    let private columnRefusal (view: RegisteredView) (metric: string) : string option =
        let columns = columnNames view

        if List.contains metric columns then
            None
        else
            Some(sprintf "View '%s' answers no column '%s'; it answers %s." view.Definition.Id metric (quoted columns))

    /// Why a view cannot be drawn as `request` asks, before anything is read,
    /// its column aside: `column` is why the view does not answer that one.
    let private requestShape
        (view: RegisteredView)
        (request: FactSeriesQuery)
        (column: string option)
        : Result<unit, string> =
        let v = view.Definition

        if request.TableId <> v.Table then
            Error(sprintf "View '%s' reads table '%s'; the series names table '%s'." v.Id v.Table request.TableId)
        elif request.SubjectLevel.IsSome then
            Error(sprintf "View '%s' decides its own rows, so a series over it takes no subject level." v.Id)
        elif request.PeriodFrom >= request.PeriodTo then
            Error(FactBrowseApi.periodRangeRefusal request.PeriodFrom request.PeriodTo)
        elif column.IsSome then
            Error column.Value
        else
            let columns = columnNames view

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

    /// Why a view cannot be drawn as `request` asks, before anything is read.
    let private seriesShape (view: RegisteredView) (request: FactSeriesQuery) : Result<unit, string> =
        requestShape view request (columnRefusal view request.Metric)

    /// A view evaluation's rows, decoded once for every column drawn of them:
    /// how many there are, and a column's cell at a row.
    type private ResultRows = {
        Count: int
        At: string -> int -> Cell
    }

    let private rowsOf (result: ViewResult) : Result<ResultRows, string> =
        match ColumnCodec.decode result.Result.Table with
        | Error e -> Error("The view's result could not be decoded: " + ColumnCodec.errorString e)
        | Ok(Ref name) -> Error(sprintf "The view's result names a source '%s' rather than carrying its rows." name)
        | Ok(Embedded table) ->
            let cells =
                table.Columns
                |> List.map (fun c -> c.Name, Array.ofList (Column.toCells c))
                |> Map.ofList

            Ok {
                Count = Table.rowCount table
                At =
                    fun column i ->
                        match cells.TryFind column with
                        | Some values -> values.[i]
                        | None -> Null
            }

    /// The series drawn from one view evaluation: one point per result row,
    /// ordered by subject path then period. The drawn column withheld marks
    /// every point withheld, with no value and no rendering; a null cell is a
    /// point with no value. The series declares no roll-up: the drawn column
    /// is the view's figure, which a pipeline may have averaged or divided,
    /// so the table metric's declaration does not follow it. Each value is
    /// shown by `render`. Pure.
    let private drawnFrom
        (request: FactSeriesQuery)
        (displayFormat: string)
        (render: decimal -> string)
        (result: ViewResult)
        (rows: ResultRows)
        : Result<FactSeries, string> =
        let cap = FactBrowseApi.clampSeriesPoints request.MaxPoints

        if rows.Count > cap then
            Error(FactBrowseApi.seriesCapRefusal rows.Count cap)
        else
            let withheldColumn =
                result.Result.Withheld |> List.tryFind (fun c -> c.Column = request.Metric)

            let withheld = withheldColumn.IsSome

            let points =
                List.init rows.Count (fun i ->
                    let value =
                        if withheld then
                            None
                        else
                            CellRead.number (rows.At request.Metric i)

                    {
                        Subject =
                            CellRead.text (rows.At FactBrowseSlice.SubjectColumn i)
                            |> Option.defaultValue ""
                        SubjectPath =
                            match CellRead.text (rows.At FactBrowseSlice.PathColumn i) with
                            | None
                            | Some "" -> []
                            | Some path -> path.Split '>' |> List.ofArray
                        PeriodFrom = CellRead.instant (rows.At FactBrowseSlice.FromColumn i)
                        PeriodTo = CellRead.instant (rows.At FactBrowseSlice.ToColumn i)
                        PeriodLabel = CellRead.text (rows.At FactBrowseSlice.LabelColumn i)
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
                WithheldCount = if withheld then rows.Count else 0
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

    /// `drawnFrom` over an evaluation's own rows.
    let private drawnSeries
        (request: FactSeriesQuery)
        (displayFormat: string)
        (render: decimal -> string)
        (result: ViewResult)
        : Result<FactSeries, string> =
        rowsOf result |> Result.bind (drawnFrom request displayFormat render result)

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

    /// A view with a request's arguments bound: its pipeline, every table it
    /// reads (its own first, then each it joins), and each table's declared
    /// metrics and subject levels in that order, or `None` when a table has
    /// none.
    type private BoundView = {
        View: RegisteredView
        Bound: Transform list
        Tables: string list
        Shapes: (FactSliceMetric list * string list) list option
    }

    /// What one evaluation of a bound view reads and walks: the pipeline, the
    /// view's own or a cut of it, each table's read, and the subject depth of
    /// the pipeline's leading roll-up or why it has none, when it was planned.
    type private ViewPlan = {
        Walks: Transform list
        Reads: FactViewTableRead list
        Leading: Result<int, string> option
    }

    /// What one read of a view holds before its pipeline walks it: the view
    /// bound, the pipeline to walk, and each table's slice, the view's own
    /// first.
    type private HeldView = {
        Bound: BoundView
        Walks: Transform list
        Slices: (string * FactSlice) list
    }

    /// A table's column as a lineage names it: the view's own (the first
    /// table) unprefixed, a joined table's under its id.
    let private lineageName (i: int) (table: string) (column: string) : string =
        if i = 0 then
            column
        else
            PipelineTool.joinedColumn table column

    /// What each of `outputs` (every output column, when `None`) is computed
    /// from when `pipeline` walks each table of `shapes` (its id, declared
    /// metrics and subject levels, the view's own first) carrying the metrics
    /// `metrics` lists for it, in that order; `None` when it cannot walk them.
    /// Pure; reads nothing.
    let private outputLineage
        (tableId: string)
        (shapes: (string * string list * string list) list)
        (outputs: Set<string> option)
        (pipeline: Transform list)
        (metrics: string list list)
        : Map<string, Set<string>> option =
        let schemas =
            List.map2
                (fun (table, _, levels) metrics ->
                    FactBrowseSlice.buildWithLevels levels metrics []
                    |> Result.toOption
                    |> Option.map (fun t -> table, t.Schema))
                shapes
                metrics

        match schemas with
        | Some(_, own) :: joined when List.forall Option.isSome joined ->
            PipelineTool.lineageJoined tableId own (joined |> List.choose id |> Map.ofList) pipeline
            |> Result.toOption
            |> Option.map (fun lineage ->
                match outputs with
                | None -> lineage
                | Some outputs -> lineage |> Map.filter (fun column _ -> outputs.Contains column))
        | _ -> None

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
        let lineageOver = outputLineage tableId shapes outputs
        let every = shapes |> List.map (fun (_, metrics, _) -> metrics)

        let rankedIn (read: Set<string>) =
            shapes
            |> List.mapi (fun i (table, metrics, _) ->
                metrics
                |> List.filter (fun m ->
                    [ "rank_desc"; "rank_asc" ]
                    |> List.exists (fun part ->
                        read.Contains(lineageName i table (FactBrowseSlice.metricColumn m part)))))

        let whole (ranked: string list list) =
            List.map2 (fun metrics ranked -> metrics, ranked, false) every ranked

        match lineageOver view every, PipelineTool.namesRead pipeline with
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
                        |> List.filter (fun m -> PipelineTool.readsMetric (lineageName i table m) read || byName m)
                    with
                    | [] -> List.truncate 1 metrics, true
                    | read -> read, false)

            if lineageOver pipeline (List.map fst chosen) = Some full then
                Ok(List.map2 (fun (metrics, rowsOnly) ranked -> metrics, ranked, rowsOnly) chosen ranked)
            else
                Error(whole ranked)

    /// The output columns a series drawing `metrics` of a view reads: them,
    /// and each row's label, subject, path and period.
    let private drawnColumns (metrics: string list) : string list =
        metrics @ FactBrowseSlice.LabelColumn :: seriesColumns

    /// Each table of a bound view with its declared metrics and subject levels.
    let private shapesOf
        (bound: BoundView)
        (shapes: (FactSliceMetric list * string list) list)
        : (string * string list * string list) list =
        List.map2
            (fun table (metrics, levels) -> table, metrics |> List.map (fun (m: FactSliceMetric) -> m.Metric), levels)
            bound.Tables
            shapes

    /// The leading roll-up of `pipeline` over its own table's read
    /// (`PipelineTool.leadingRollUp`).
    let private leadingOf
        (shapes: (string * string list * string list) list)
        (reads: FactViewTableRead list)
        (pipeline: Transform list)
        : Result<int, string> option =
        match shapes, reads with
        | (_, _, levels) :: _, own :: _ -> Some(PipelineTool.leadingRollUp levels own.Slice.Metrics own.Grain pipeline)
        | _ -> None

    /// The view `source` names, over `views`, with its arguments bound: found
    /// by id, `shaped` asked whether it can be drawn, and its tables' declared
    /// `shape` taken when every one of them has one.
    let private bindView
        (views: RegisteredView list)
        (shape: (string -> Result<FactSliceMetric list * string list, string>) option)
        (shaped: RegisteredView -> Result<unit, string>)
        (source: FactSeriesViewSource)
        : Result<BoundView, ViewCitationRefusal> =
        match views |> List.tryFind (fun v -> v.Definition.Id = source.ViewId) with
        | None -> Error(ViewCitationRefusal.UndeclaredView(source.ViewId, views |> List.map _.Definition.Id))
        | Some view ->
            let id = view.Definition.Id

            shaped view
            |> Result.mapError (fun reason -> ViewCitationRefusal.ReadRefused(id, reason))
            |> Result.bind (fun () ->
                seriesArguments view source.Arguments
                |> Result.mapError (fun reason -> ViewCitationRefusal.ArgumentsNotTaken(id, reason)))
            |> Result.map (fun arguments ->
                let tables = view.Definition.Table :: view.Joins

                {
                    View = view
                    Bound = Transform.substitute arguments view.Pipeline
                    Tables = tables
                    Shapes =
                        shape
                        |> Option.bind (fun shapeOf ->
                            let answered = tables |> List.map shapeOf

                            if List.forall Result.isOk answered then
                                Some(answered |> List.choose Result.toOption)
                            else
                                None)
                })

    /// What a bound view reads and walks to answer `request`. With the
    /// tables' declared shapes, each read names only the metrics the view
    /// reads and ranks only those whose ranking it reads (`narrowed`);
    /// without them every read names every metric. When `drawn`, the pipeline
    /// is first cut to the columns the series draws (`PipelineTool.cutTo`:
    /// the request's column, the row's subject, path, period and label), and
    /// each read names only what those columns read; when that narrowing is
    /// not kept, the view is read whole. Pure.
    let private planOf (drawn: bool) (bound: BoundView) (request: FactSeriesQuery) : ViewPlan =
        let readOf (table: string) (metrics: string list, ranked: string list, rowsOnly: bool) : FactViewTableRead = {
            Slice = {
                TableId = table
                PeriodFrom = request.PeriodFrom
                PeriodTo = request.PeriodTo
                SubjectPrefix = request.SubjectPrefix
                Metrics = metrics
            }
            Ranked = ranked
            Grain = FactPeriodGrain.ofRequest request.Grain
            RowsOnly = rowsOnly
        }

        match bound.Shapes with
        | None -> {
            Walks = bound.Bound
            Reads = bound.Tables |> List.map (fun table -> readOf table ([], [], false))
            Leading = None
          }
        | Some shapes ->
            let shapes = shapesOf bound shapes

            let narrowedTo (pipeline: Transform list) (outputs: Set<string> option) =
                narrowed bound.View.Definition.Table bound.Bound pipeline outputs shapes

            let cut =
                if drawn then
                    let columns = drawnColumns [ request.Metric ]

                    PipelineTool.cutTo columns bound.View.Joins bound.Bound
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
                    match narrowedTo bound.Bound None with
                    | Ok reads
                    | Error reads -> bound.Bound, reads

            let reads = List.map2 readOf bound.Tables reads

            {
                Walks = pipeline
                Reads = reads
                Leading = leadingOf shapes reads pipeline
            }

    /// `step` over each of `items` in turn, stopping at the first refusal.
    let private inTurn (step: 'a -> Async<Result<'b, string>>) (items: 'a list) : Async<Result<'b list, string>> =
        let rec go acc items = async {
            match items with
            | [] -> return Ok(List.rev acc)
            | item :: rest ->
                match! step item with
                | Error reason -> return Error reason
                | Ok answer -> return! go (answer :: acc) rest
        }

        go [] items

    /// Every table of a plan read, by table id: the view's own first, with the
    /// plan's leading roll-up, then each it joins, stopping at the first
    /// refusal.
    let private readTables
        (read: FactViewTableRead -> Result<int, string> option -> Async<Result<'slice, string>>)
        (plan: ViewPlan)
        : Async<Result<(string * 'slice) list, string>> =
        plan.Reads
        |> List.mapi (fun i r -> r, (if i = 0 then plan.Leading else None))
        |> inTurn (fun (r, leading) -> async {
            let! slice = read r leading
            return slice |> Result.map (fun slice -> r.Slice.TableId, slice)
        })

    /// `pipeline`, a bound view's own or a cut of it, evaluated by `evaluate`
    /// over the slices its tables were read as, or why it was refused.
    let private walked
        (evaluate: ViewEvaluation)
        (bound: BoundView)
        (request: FactSeriesQuery)
        (readAt: DateTime)
        (slices: (string * FactSlice) list)
        (pipeline: Transform list)
        : Result<ViewResult, string> =
        let view = bound.View

        match slices with
        | [] -> Error(sprintf "View '%s': its table was not read." view.Definition.Id)
        | (_, slice) :: joined ->
            let pipelineRequest = {
                TableId = view.Definition.Table
                PeriodFrom = request.PeriodFrom
                PeriodTo = request.PeriodTo
                PathPrefix = request.SubjectPrefix
                Metrics = []
                Pipeline = view.Definition.Pipeline
            }

            evaluate view pipeline pipelineRequest slice joined readAt
            |> Result.mapError PipelineRefusal.describe

    /// A drawn column's display format, and how it renders a value: as the
    /// metric `metric` answers for its name renders, when it answers one.
    /// Otherwise the format is its table metric's, as declared, whether or not
    /// the read named the metric (`slice` carries it when no shape does).
    let private shownAs
        (metric: string -> MetricDefinition option)
        (bound: BoundView)
        (slice: FactSlice)
        (column: string)
        : string * (decimal -> string) =
        let declared =
            match bound.Shapes with
            | Some((metrics, _) :: _) -> metrics
            | _ -> slice.Metrics

        let definition = metric column

        let format =
            match definition with
            | Some d -> DisplayFormatText.ofFormat d.DisplayFormat
            | None ->
                declared
                |> List.tryFind (fun m -> m.Metric = column)
                |> Option.map _.DisplayFormat
                |> Option.defaultValue ""

        format, renderingOf definition format

    /// The view a view-sourced request names, over `views` (`bindView`), its
    /// own table and every table it joins read through `read` over the
    /// request's period range and subject prefix as `planOf` plans them, and
    /// not yet walked. With `readLeading`, the view's own table is read
    /// through it, given the subject depth of the pipeline's leading roll-up
    /// or why it has none (`PipelineTool.leadingRollUp`), so the store's
    /// grouped result may answer the roll-up. Refusals name what to repair.
    let private holdView
        (drawn: bool)
        (views: RegisteredView list)
        (shape: (string -> Result<FactSliceMetric list * string list, string>) option)
        (read: FactViewTableRead -> Async<Result<FactSlice, string>>)
        (readLeading: (FactViewTableRead -> Result<int, string> -> Async<Result<FactSlice, string>>) option)
        (request: FactSeriesQuery)
        (source: FactSeriesViewSource)
        : Async<Result<HeldView, ViewCitationRefusal>> =
        async {
            match bindView views shape (fun view -> seriesShape view request) source with
            | Error refusal -> return Error refusal
            | Ok bound ->
                let plan = planOf drawn bound request

                let readTable (r: FactViewTableRead) (leading: Result<int, string> option) =
                    match readLeading, leading with
                    | Some readLeading, Some leading -> readLeading r leading
                    | _ -> read r

                let! slices = readTables readTable plan

                return
                    slices
                    |> Result.map (fun slices -> {
                        Bound = bound
                        Walks = plan.Walks
                        Slices = slices
                    })
                    |> Result.mapError (fun reason -> ViewCitationRefusal.ReadRefused(bound.View.Definition.Id, reason))
        }

    /// A held view evaluated as the view's own tool evaluates it
    /// (`evaluate`), or why it was refused. Pure.
    let private walkHeld
        (metric: string -> MetricDefinition option)
        (readAt: DateTime)
        (request: FactSeriesQuery)
        (held: HeldView)
        : Result<ViewRead, ViewCitationRefusal> =
        walked evaluateBound held.Bound request readAt held.Slices held.Walks
        |> Result.map (fun result ->
            let slice = snd held.Slices.Head
            let format, render = shownAs metric held.Bound slice request.Metric

            {
                Pipeline = held.Walks
                Slice = slice
                Result = result
                Format = format
                Render = render
            })
        |> Result.mapError (fun reason -> ViewCitationRefusal.ReadRefused(held.Bound.View.Definition.Id, reason))

    /// `holdView`, then `walkHeld`: one read of a view and its evaluation.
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
            let! held = holdView drawn views shape read readLeading request source
            return held |> Result.bind (walkHeld metric readAt request)
        }

    /// A refused view read as a series answers it.
    let private seriesRefusal (refusal: ViewCitationRefusal) : string =
        match refusal with
        | ViewCitationRefusal.UndeclaredView(view, declared) ->
            sprintf "No view '%s' is registered; the registered views are %s." view (quoted declared)
        | ViewCitationRefusal.ArgumentsNotTaken(_, reason)
        | ViewCitationRefusal.ReadRefused(_, reason) -> reason
        | refusal -> ViewCitation.describe refusal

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
            let! read = readView true views metric shape read readLeading readAt request source

            return
                read
                |> Result.mapError seriesRefusal
                |> Result.bind (fun read -> drawnSeries request read.Format read.Render read.Result)
        }

    /// The one plan that answers every column of `metrics` at once, from the
    /// plan that answers each alone (`plans`): each table read once for the
    /// union of the metrics they read and the metrics they rank, for its rows
    /// only when every one of them reads it so, and the pipeline cut to all
    /// the columns. `None` when the cut does not walk that union to the same
    /// columns over the lineage each has in the view, as `narrowed` holds one
    /// column's cut to: each column is then read alone. Pure.
    let private together (bound: BoundView) (metrics: string list) (plans: ViewPlan list) : ViewPlan option =
        bound.Shapes
        |> Option.bind (fun shapes ->
            let shapes = shapesOf bound shapes

            let reads =
                shapes
                |> List.mapi (fun i (_, declared, _) ->
                    let reads = plans |> List.map (fun plan -> plan.Reads[i])

                    let named (by: FactViewTableRead -> string list) =
                        declared
                        |> List.filter (fun m -> reads |> List.exists (fun r -> List.contains m (by r)))

                    {
                        reads.Head with
                            Slice = {
                                reads.Head.Slice with
                                    Metrics = named _.Slice.Metrics
                            }
                            Ranked = named _.Ranked
                            RowsOnly = reads |> List.forall _.RowsOnly
                    })

            let columns = drawnColumns metrics

            let lineage =
                outputLineage bound.View.Definition.Table shapes (Some(Set.ofList columns))

            let whole =
                lineage bound.Bound (shapes |> List.map (fun (_, declared, _) -> declared))

            PipelineTool.cutTo columns bound.View.Joins bound.Bound
            |> Result.toOption
            |> Option.filter (fun cut ->
                whole.IsSome
                && lineage cut (reads |> List.map (fun r -> r.Slice.Metrics)) = whole)
            |> Option.map (fun cut -> {
                Walks = cut
                Reads = reads
                Leading = leadingOf shapes reads cut
            }))

    /// The series of each column `request` names of the view `source` names,
    /// over `views`, each as `seriesWith` answers it alone. `evaluate` is
    /// `evaluateBound`, taken as a value so a test can count the walks.
    ///
    /// The columns are one read and one walk (`together`) as far as that is
    /// shown to answer each as its own read does, and every column it does not
    /// answer is read alone:
    ///
    /// - a column refused before the walk: one the view does not answer, one a
    ///   metric of whose tables does not add up at the grain, and all of them
    ///   when the request itself is refused. Its own read says why, having
    ///   judged and audited what it reads before that;
    /// - every column, where no one plan serves them all, or the one read is
    ///   refused, or its rows are not each metric's own
    ///   (`FactViewHeldSlice.SameRows`). That is decided over every table
    ///   before the gate is asked about any, so rows no column is answered
    ///   from are never judged;
    /// - a column the walk refuses. A walk of them all refused is made again a
    ///   column at a time over the slices already judged, since together the
    ///   columns can pass the result cap each is inside; and a column whose own
    ///   walk over them is refused may still be inside it over the narrower
    ///   slice its own read holds.
    ///
    /// Each column keeps its own disclosure: its withheld marks and counts are
    /// those of the metrics its lineage reads, which the one plan holds to its
    /// lineage in the view.
    let internal seriesColumnsWith
        (evaluate: ViewEvaluation)
        (views: RegisteredView list)
        (inputs: FactViewInputs)
        (readAt: DateTime)
        (request: FactSeriesColumnsQuery)
        (source: FactSeriesViewSource)
        : Async<FactSeriesColumn list> =
        async {
            let single metric =
                FactSeriesColumnsQuery.single metric request

            // Everything the columns share: any one of them says it.
            let shared = single ""

            // The columns `own` plans, drawn of the tables `plan` reads.
            let drawnTogether (bound: BoundView) (own: (string * ViewPlan) list) (plan: ViewPlan) = async {
                match! readTables inputs.ReadTogether plan with
                | Ok held when held |> List.forall (fun (_, slice) -> slice.SameRows.Value) ->
                    let! slices =
                        held
                        |> inTurn (fun (table, slice) -> async {
                            let! slice = slice.Judge()
                            return slice |> Result.map (fun slice -> table, slice)
                        })

                    let drawn (slices: (string * FactSlice) list) =
                        let walk = walked evaluate bound shared readAt slices

                        let draw (result: ViewResult) (rows: Result<ResultRows, string>) (metric: string) =
                            let format, render = shownAs inputs.Metric bound (snd slices.Head) metric

                            rows
                            |> Result.bind (drawnFrom (single metric) format render result)
                            |> Result.map (fun series -> metric, series)

                        match walk plan.Walks with
                        | Ok result ->
                            let rows = rowsOf result
                            own |> List.map (fst >> draw result rows)
                        | Error _ ->
                            own
                            |> List.map (fun (metric, own) ->
                                walk own.Walks |> Result.bind (fun result -> draw result (rowsOf result) metric))

                    return
                        slices
                        |> Result.map (drawn >> List.choose Result.toOption)
                        |> Result.defaultValue []
                | _ -> return []
            }

            let! together =
                match bindView views (Some inputs.Shape) (fun view -> requestShape view shared None) source with
                | Error _ -> async.Return []
                | Ok bound ->
                    let summable (plan: ViewPlan) =
                        plan.Reads |> List.forall (inputs.Unsummable >> Option.isNone)

                    let own =
                        request.Metrics
                        |> List.filter (fun metric -> (columnRefusal bound.View metric).IsNone)
                        |> List.map (fun metric -> metric, planOf true bound (single metric))
                        |> List.filter (snd >> summable)

                    if List.length own < 2 then
                        async.Return []
                    else
                        together bound (List.map fst own) (List.map snd own)
                        |> Option.filter summable
                        |> Option.map (drawnTogether bound own)
                        |> Option.defaultValue (async.Return [])

            let together = Map.ofList together

            let! columns =
                request.Metrics
                |> List.map (fun metric -> async {
                    let! series =
                        match together.TryFind metric with
                        | Some series -> async.Return(Ok series)
                        | None ->
                            seriesWith
                                views
                                inputs.Metric
                                (Some inputs.Shape)
                                inputs.Read
                                (Some inputs.ReadLeading)
                                readAt
                                (single metric)
                                source

                    return { Metric = metric; Series = series }
                })
                |> Async.Sequential

            return List.ofArray columns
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
        bindView views None (fun view -> seriesShape view request) source
        |> Result.map _.Tables
        |> Result.mapError seriesRefusal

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

              member _.ReadSeriesColumnsFrom(inputs, readAt, request, source) =
                  seriesColumnsWith evaluateBound views inputs readAt request source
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

    /// The bucket a reference cites: its period grain, and the periods of
    /// the table's own grain it summed, in order.
    type private CitedBucket = {
        Grain: string
        Members: (DateTime * DateTime) list
    }

    /// A cited view point, as its reference names it.
    type private CitedPoint = {
        View: string
        Version: string
        Source: FactSeriesViewSource
        Request: FactSeriesQuery
        Subject: string list
        PeriodFrom: DateTime
        PeriodTo: DateTime
        Bucket: CitedBucket option
    }

    /// One period as a reference writes it: `<from>..<to>`.
    let private periodText (from: DateTime, until: DateTime) : string =
        ViewCitation.instant from + ".." + ViewCitation.instant until

    /// The periods a `periodText` list joined by `,` names, in order; `None`
    /// when one is not a period or there is none.
    let private periodsOf (text: string) : (DateTime * DateTime) list option =
        let periods =
            text.Split ','
            |> List.ofArray
            |> List.map (fun period ->
                match period.Split([| ".." |], StringSplitOptions.None) with
                | [| from; until |] ->
                    match instantOf from, instantOf until with
                    | Some from, Some until when from < until -> Some(from, until)
                    | _ -> None
                | _ -> None)

        if List.forall Option.isSome periods then
            Some(List.choose id periods)
        else
            None

    /// The reference id (the part after `view:`) naming a point of the
    /// `column` a page draws through the view `source` names, read under
    /// `prefix` over [`readFrom`, `readTo`):
    /// `<view>@<version>/<column>/<read subject>/<read from>/<read to>/<subject>/<from>/<to>[/@<grain>/<member>,…][/<name>=<type>:<value>]…`,
    /// each segment escaped, the arguments ordered by name. A point at the
    /// table's own periods names no grain; a bucket names its grain and the
    /// periods of the table's own grain it summed, each `<from>..<to>`.
    let private referenceId
        (identity: FactSeriesViewIdentity)
        (source: FactSeriesViewSource)
        (column: string)
        (prefix: string list)
        (readFrom: DateTime, readTo: DateTime)
        (subject: string list)
        (from: DateTime, until: DateTime)
        (bucket: CitedBucket option)
        =
        [
            escape identity.ViewId + "@" + escape identity.Version
            escape column
            escape (pathText prefix)
            ViewCitation.instant readFrom
            ViewCitation.instant readTo
            escape (pathText subject)
            ViewCitation.instant from
            ViewCitation.instant until
            match bucket with
            | Some b ->
                "@" + escape b.Grain
                b.Members |> List.map periodText |> String.concat ","
            | None -> ()
            yield!
                source.Arguments
                |> Map.toList
                |> List.map (fun (name, value) -> escape name + "=" + escape (typedText value))
        ]
        |> String.concat "/"

    /// The `view:` reference a narrative cites `point` of `series` by: the
    /// series a page draws through the view `source` names (`QuerySeries`
    /// with `FactSeriesQuery.View`), and the point on it. A withheld point,
    /// a point with no number and a series not drawn from a view are never
    /// citable, and are refused by name. A bucket of a series read at a
    /// coarser period grain is refused, naming `bucketCitation`, which reads
    /// the periods the bucket summed and names them.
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
                    "The series was read at the period grain '%s': a bucket's figure is cited by the reference ViewRegistry.bucketCitation mints, which reads the periods the bucket summed."
                    series.Grain
            )
        | Some _ when point.Withheld ->
            Error(sprintf "The point for '%s' is withheld, and a withheld point is never citable." point.Subject)
        | Some _ when point.Value.IsNone -> Error(sprintf "The point for '%s' holds no number to cite." point.Subject)
        | Some identity ->
            Ok(
                ViewCitation.ReferenceKind
                + ":"
                + referenceId
                    identity
                    source
                    series.Metric
                    series.SubjectPrefix
                    (series.PeriodFrom, series.PeriodTo)
                    point.SubjectPath
                    (point.PeriodFrom, point.PeriodTo)
                    None
            )

    let private parseReference (referenceId: string) : CitedPoint option =
        let unescape (text: string) : string = Uri.UnescapeDataString text

        match referenceId.Split '/' |> List.ofArray with
        | head :: column :: prefix :: readFrom :: readTo :: subject :: from :: until :: rest ->
            // A bucket's grain is the one segment that opens with `@`: an
            // escaped argument name never does.
            let bucket, arguments =
                match rest with
                | grain :: members :: arguments when grain.StartsWith "@" ->
                    Some(
                        periodsOf (unescape members)
                        |> Option.map (fun members -> {
                            Grain = unescape (grain.Substring 1)
                            Members = members
                        })
                    ),
                    arguments
                | arguments -> None, arguments

            let arguments = arguments |> List.map (unescape >> argumentOf)

            // The view id and its version are escaped apart, so the `@` between
            // them is the only one left in the segment.
            match head.Split '@', bucket with
            | [| view; version |], (None | Some(Some _)) ->
                match
                    instantOf (unescape readFrom),
                    instantOf (unescape readTo),
                    instantOf (unescape from),
                    instantOf (unescape until)
                with
                | Some readFrom, Some readTo, Some from, Some until when arguments |> List.forall Option.isSome ->
                    let view = unescape view

                    let source = {
                        ViewId = view
                        Arguments = arguments |> List.choose id |> Map.ofList
                    }

                    let bucket = Option.flatten bucket

                    Some {
                        View = view
                        Version = unescape version
                        Source = source
                        Request = {
                            TableId = ""
                            Metric = unescape column
                            SubjectPrefix = pathOf (unescape prefix)
                            SubjectLevel = None
                            PeriodFrom = readFrom
                            PeriodTo = readTo
                            MaxPoints = FactBrowseApi.MaxSeriesPoints
                            View = Some source
                            Grain = bucket |> Option.map _.Grain
                        }
                        Subject = pathOf (unescape subject)
                        PeriodFrom = from
                        PeriodTo = until
                        Bucket = bucket
                    }
                | _ -> None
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

    /// The period bounds of every row of the slice table `source`.
    let private periodCells (source: Table) =
        let instants column =
            PipelineTool.cellsOf column source |> List.map CellRead.instant |> Array.ofList

        instants FactBrowseSlice.FromColumn, instants FactBrowseSlice.ToColumn

    /// The subject path of every row of the slice table `source`.
    let private pathCells (source: Table) : string[] =
        PipelineTool.cellsOf FactBrowseSlice.PathColumn source
        |> List.map (CellRead.text >> Option.defaultValue "")
        |> Array.ofList

    /// The slice table `read` evaluated, and the rows of it whose subject path
    /// and period `keep` keeps.
    let private sliceRowsWhere (read: ViewRead) (keep: string -> DateTime -> DateTime -> bool) =
        FactBrowseSlice.decode read.Slice
        |> Result.toOption
        |> Option.map (fun source ->
            let paths = pathCells source
            let froms, tos = periodCells source

            source,
            [ 0 .. paths.Length - 1 ]
            |> List.filter (fun i -> keep paths[i] froms[i] tos[i]))

    /// The slice table `read` evaluated, and the rows of it at `subject` over
    /// [`from`, `until`).
    let private sliceRowsAt (read: ViewRead) (subject: string list) (from: DateTime) (until: DateTime) =
        sliceRowsWhere read (fun path f t -> path = pathText subject && f = from && t = until)

    /// Whether every step of `pipeline` keeps a result row the image of one
    /// point's slice rows, copying the subject path and both period bounds.
    let private keepsPoints (pipeline: Transform list) : bool =
        match pointCopies pipeline with
        | Some copies ->
            copies.TryFind FactBrowseSlice.PathColumn = Some FactBrowseSlice.PathColumn
            && copies.TryFind FactBrowseSlice.FromColumn = Some FactBrowseSlice.FromColumn
            && copies.TryFind FactBrowseSlice.ToColumn = Some FactBrowseSlice.ToColumn
        | None -> false

    /// The rows of `read`'s own table inside [`from`, `until`) a point at a
    /// subject stands on, by subject: the rows at that subject when the view
    /// keeps each result row the image of one point's slice rows
    /// (`keepsPoints`), and otherwise every row the read holds there. The
    /// slice is decoded once, however many subjects are asked.
    let private rowsWithin
        (read: ViewRead)
        (from: DateTime)
        (until: DateTime)
        : (Table * (string list -> int list)) option =
        sliceRowsWhere read (fun _ f t -> f >= from && t <= until)
        |> Option.map (fun (source, rows) ->
            if keepsPoints read.Pipeline then
                let paths = pathCells source
                let bySubject = rows |> List.groupBy (fun i -> paths[i]) |> Map.ofList
                source, (fun subject -> bySubject.TryFind(pathText subject) |> Option.defaultValue [])
            else
                source, (fun _ -> rows))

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

    /// The published facts behind the drawn `column` at `rows` of `read`'s
    /// own table, and whether they are the point's own. When the view keeps
    /// each result row the image of one point's slice rows (`rows` is then
    /// `Some`), and the column reads no row position or ranking, they are the
    /// admitted facts of the metrics the column's lineage reads in exactly
    /// those rows: one fact for a point over a single fact. Otherwise they
    /// are every fact the read's lineage read (`PipelineToolResult.FactIds`),
    /// a superset and never a subset. A bucket's head carries no fact id,
    /// and its empty id is never counted as a fact.
    let private factsBehindRows
        (read: ViewRead)
        (column: string)
        (rows: (Table * int list) option)
        : string list * int * bool =
        let wholeRead () =
            let ids = read.Result.Result.FactIds
            let empty = ids |> List.filter String.IsNullOrEmpty |> List.length
            ids |> List.filter (String.IsNullOrEmpty >> not), read.Result.Result.FactIdCount - empty, false

        match rows with
        | Some(source, rows) ->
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
                        |> List.filter (String.IsNullOrEmpty >> not)
                        |> List.distinct

                    facts, List.length facts, true
        | None -> wholeRead ()

    /// The published facts behind the point at `subject` over
    /// [`from`, `until`) of the drawn `column`, and whether they are the
    /// point's own (`factsBehindRows`).
    let private factsBehind
        (read: ViewRead)
        (column: string)
        (subject: string list)
        (from: DateTime)
        (until: DateTime)
        : string list * int * bool =
        factsBehindRows
            read
            column
            (if keepsPoints read.Pipeline then
                 sliceRowsAt read subject from until
             else
                 None)

    /// Whether `read`'s column formats a fraction as a percentage.
    let private percentAsFraction (read: ViewRead) : bool =
        read.Format.StartsWith("P", StringComparison.OrdinalIgnoreCase)
        || read.Format.Contains "%"

    /// The point `found` of `series`, which `read` drew through view `viewId`,
    /// at `subject` over [`from`, `until`), with its number and its rendering;
    /// or the check of a point that cannot be cited: withheld when the read
    /// withheld a fact there, and otherwise refused by name.
    let private citedPoint
        (viewId: string)
        (read: ViewRead)
        (series: FactSeries)
        (subject: string list)
        (from: DateTime)
        (until: DateTime)
        (found: FactSeriesPoint option)
        : Result<FactSeriesPoint * decimal * string, ViewCitationCheck> =
        let period = periodText (from, until)

        match found with
        | None ->
            match withheldAt read subject from until with
            | Some policyRef -> Error(ViewCitationWithheld policyRef)
            | None -> Error(ViewCitationRefused(ViewCitationRefusal.NoSuchPoint(viewId, pathText subject, period)))
        | Some point when point.Withheld ->
            Error(
                ViewCitationWithheld(
                    series.Withheld
                    |> List.tryHead
                    |> Option.map _.PolicyRef
                    |> Option.defaultValue "withheld"
                )
            )
        | Some point ->
            match point.Value, point.Rendering with
            | Some value, Some rendering -> Ok(point, value, rendering)
            | _ -> Error(ViewCitationRefused(ViewCitationRefusal.PointWithoutValue(viewId, pathText subject, period)))

    /// A bucket read again for a reader: its point on the series read at its
    /// grain, with its number and rendering, the read that drew it, the
    /// periods of the table's own grain it summed, and the read of them.
    type private BucketFigure = {
        Point: FactSeriesPoint
        Value: decimal
        Rendering: string
        Series: FactSeries
        Read: ViewRead
        Members: (DateTime * DateTime) list
        Days: ViewRead
    }

    /// The buckets of one series: the series, and the figure of each bucket
    /// asked of it or the check that refused it, by subject and bucket start.
    type private BucketFigures = {
        Drawn: FactSeries
        Figures: Map<string list * DateTime, Result<BucketFigure, ViewCitationCheck>>
    }

    /// The refusal of a period grain with no buckets.
    let private sumsNoBuckets (viewId: string) (grain: string) : ViewCitationRefusal =
        ViewCitationRefusal.ReadRefused(
            viewId,
            sprintf
                "the period grain '%s' sums no buckets; the coarser grains are %s"
                grain
                (FactPeriodGrain.all |> List.tail |> quoted)
        )

    /// The end of the bucket of `grain` starting `from`, or the refusal of an
    /// instant that starts none.
    let private bucketEnd (viewId: string) (grain: string) (from: DateTime) : Result<DateTime, ViewCitationCheck> =
        match FactPeriodGrain.bucketOf grain from with
        | None -> Error(ViewCitationRefused(sumsNoBuckets viewId grain))
        | Some(start, _) when start <> from ->
            Error(
                ViewCitationRefused(
                    ViewCitationRefusal.ReadRefused(
                        viewId,
                        sprintf
                            "%s does not start a bucket of the period grain '%s'; the bucket holding it starts %s"
                            (ViewCitation.instant from)
                            grain
                            (ViewCitation.instant start)
                    )
                )
            )
        | Some(_, until) -> Ok until

    /// `f` over every item of `items`, or the first refusal, in order.
    let private eachOk (f: 'a -> Result<'b, 'e>) (items: 'a list) : Result<'b list, 'e> =
        List.foldBack
            (fun item rest -> f item |> Result.bind (fun b -> rest |> Result.map (fun bs -> b :: bs)))
            items
            (Ok [])

    /// `held`, whose read covers each of `buckets` whole, as a read of one of
    /// them alone holds it: of every table, the rows whose period overlaps the
    /// bucket, which are the rows a read of a range takes. Row numbers,
    /// rankings and counts stay the whole read's. One bucket is the read
    /// itself. Each slice is decoded once, whatever the number of buckets;
    /// reads nothing.
    let private overBucket
        (buckets: (DateTime * DateTime) list)
        (held: HeldView)
        : DateTime * DateTime -> Result<HeldView, ViewCitationRefusal> =
        match buckets with
        | [ _ ] -> fun _ -> Ok held
        | _ ->
            let prepared =
                held.Slices
                |> eachOk (fun (table, slice) -> FactBrowseSlice.hold slice |> Result.map (fun s -> table, s))

            let narrowed (from: DateTime, until: DateTime) (table: string, slice: FactBrowseSlice.Held) =
                let instant (t: DateTime) =
                    Lit(Timestamp(FactBrowseSlice.timestampText t))

                DataFrame.evalPrepared
                    (fun name -> Error(UnresolvedSource name))
                    Map.empty
                    [
                        Filter(
                            Binary(
                                And,
                                Binary(Lt, Col FactBrowseSlice.FromColumn, instant until),
                                Binary(Gt, Col FactBrowseSlice.ToColumn, instant from)
                            )
                        )
                    ]
                    slice.Prepared
                |> Result.mapError DataFrame.errorString
                |> Result.bind FactBrowseSlice.encode
                |> Result.map (fun rows ->
                    table,
                    {
                        slice.Slice with
                            PeriodFrom = from
                            PeriodTo = until
                            Table = rows
                    })

            fun bucket ->
                prepared
                |> Result.bind (eachOk (narrowed bucket))
                |> Result.map (fun slices -> { held with Slices = slices })
                |> Result.mapError (fun reason ->
                    ViewCitationRefusal.ReadRefused(held.Bound.View.Definition.Id, reason))

    /// The periods of the table's own grain the bucket [`from`, `until`) of a
    /// subject sums, by subject, from `days`, the read of them: those the
    /// view's own table holds a row for (`rowsWithin`), in order. A period
    /// with no row is not named, one withheld in any metric read withholds the
    /// bucket, and a bucket holding none is refused.
    let private summedPeriods
        (viewId: string)
        (days: ViewRead)
        (from: DateTime, until: DateTime)
        : string list -> Result<(DateTime * DateTime) list, ViewCitationCheck> =
        let refused reason =
            Error(ViewCitationRefused(ViewCitationRefusal.ReadRefused(viewId, reason)))

        match rowsWithin days from until with
        | None -> fun _ -> refused "the bucket's periods could not be read at the table's own grain"
        | Some(table, rowsOf) ->
            let froms, tos = periodCells table

            let withheld =
                days.Slice.Metrics
                |> List.map (fun m ->
                    PipelineTool.cellsOf (FactBrowseSlice.metricColumn m.Metric "withheld") table
                    |> Array.ofList)

            fun subject ->
                let rows = rowsOf subject

                match
                    withheld
                    |> List.tryPick (fun cells -> rows |> List.tryPick (fun i -> CellRead.text cells[i])),
                    rows |> List.map (fun i -> froms[i], tos[i]) |> List.distinct |> List.sort
                with
                | Some policyRef, _ -> Error(ViewCitationWithheld policyRef)
                | None, [] ->
                    refused (
                        sprintf
                            "the bucket %s of '%s' holds no period at the table's own grain"
                            (periodText (from, until))
                            (pathText subject)
                    )
                | None, periods -> Ok periods

    /// The buckets `asked` names of the series `request` reads at its coarser
    /// grain, each a subject and a bucket's start, from two reads of the view
    /// whatever their number: one at the request's grain over its range, which
    /// sums each subject's heads into buckets (and refuses a metric that does
    /// not add up), for the figures; and one at the table's own grain, for the
    /// periods each bucket summed (`summedPeriods`). The second covers from
    /// the first bucket's start to the last one's end; it is not made when no
    /// bucket has a figure. What it holds is then taken a bucket at a time
    /// (`overBucket`) and walked, so a bucket answers what a read of it alone
    /// answers, the cap on a walk's result included. A refusal of either read
    /// refuses the whole; any other is one bucket's. The caller has refused a
    /// range that cuts a bucket: its figure would sum fewer periods than are
    /// named. Pure over `read`.
    let private readBuckets
        (views: RegisteredView list)
        (metric: string -> MetricDefinition option)
        (shape: (string -> Result<FactSliceMetric list * string list, string>) option)
        (read: FactViewTableRead -> Async<Result<FactSlice, string>>)
        (readAt: DateTime)
        (request: FactSeriesQuery)
        (source: FactSeriesViewSource)
        (asked: FactSeries -> (string list * DateTime) list)
        : Async<Result<BucketFigures, ViewCitationRefusal>> =
        async {
            let viewId = source.ViewId
            let grain = FactPeriodGrain.ofRequest request.Grain
            let! weeks = readView true views metric shape read None readAt request source

            let drawn =
                weeks
                |> Result.bind (fun weeks ->
                    drawnSeries request weeks.Format weeks.Render weeks.Result
                    |> Result.map (fun series -> weeks, series)
                    |> Result.mapError (fun reason -> ViewCitationRefusal.ReadRefused(viewId, reason)))

            match drawn with
            | Error refusal -> return Error refusal
            | Ok(weeks, series) ->
                let points =
                    series.Points
                    |> List.distinctBy (fun p -> p.SubjectPath, p.PeriodFrom, p.PeriodTo)
                    |> List.map (fun p -> (p.SubjectPath, p.PeriodFrom, p.PeriodTo), p)
                    |> Map.ofList

                let cited =
                    asked series
                    |> List.distinct
                    |> List.map (fun (subject, from) ->
                        (subject, from),
                        bucketEnd viewId grain from
                        |> Result.bind (fun until ->
                            points.TryFind((subject, from, until))
                            |> citedPoint viewId weeks series subject from until))

                let buckets =
                    cited
                    |> List.choose (snd >> Result.toOption)
                    |> List.map (fun (point, _, _) -> point.PeriodFrom, point.PeriodTo)
                    |> List.distinct

                let! days = async {
                    if buckets.IsEmpty then
                        return Ok Map.empty
                    else
                        let native = {
                            request with
                                PeriodFrom = buckets |> List.map fst |> List.min
                                PeriodTo = buckets |> List.map snd |> List.max
                                Grain = None
                        }

                        let! held = holdView true views shape read None native source

                        return
                            held
                            |> Result.map (fun held ->
                                let over = overBucket buckets held

                                buckets
                                |> List.map (fun bucket ->
                                    fst bucket,
                                    over bucket
                                    |> Result.bind (
                                        walkHeld metric readAt {
                                            native with
                                                PeriodFrom = fst bucket
                                                PeriodTo = snd bucket
                                        }
                                    )
                                    |> Result.map (fun days -> days, summedPeriods viewId days bucket)
                                    |> Result.mapError ViewCitationRefused)
                                |> Map.ofList)
                }

                return
                    days
                    |> Result.map (fun days -> {
                        Drawn = series
                        Figures =
                            cited
                            |> List.map (fun ((subject, from), point) ->
                                (subject, from),
                                point
                                |> Result.bind (fun (point, value, rendering) ->
                                    days[from]
                                    |> Result.bind (fun (days, periodsOf) ->
                                        periodsOf subject
                                        |> Result.map (fun members -> {
                                            Point = point
                                            Value = value
                                            Rendering = rendering
                                            Series = series
                                            Read = weeks
                                            Members = members
                                            Days = days
                                        }))))
                            |> Map.ofList
                    })
        }

    /// The bucket of `request`'s coarser grain starting `from`, at `subject`
    /// (`readBuckets` of it alone, so the second read is of the bucket
    /// alone). An instant that starts no bucket, and then a range that cuts
    /// one, is refused before anything is read.
    let private readBucket
        (views: RegisteredView list)
        (metric: string -> MetricDefinition option)
        (shape: (string -> Result<FactSliceMetric list * string list, string>) option)
        (read: FactViewTableRead -> Async<Result<FactSlice, string>>)
        (readAt: DateTime)
        (request: FactSeriesQuery)
        (source: FactSeriesViewSource)
        (subject: string list)
        (from: DateTime)
        : Async<Result<BucketFigure, ViewCitationCheck>> =
        async {
            let whole =
                bucketEnd source.ViewId (FactPeriodGrain.ofRequest request.Grain) from
                |> Result.bind (fun _ ->
                    FactPeriodGrain.check request.Grain request.PeriodFrom request.PeriodTo
                    |> Result.mapError (fun reason ->
                        ViewCitationRefused(ViewCitationRefusal.ReadRefused(source.ViewId, reason))))

            match whole with
            | Error check -> return Error check
            | Ok _ ->
                match! readBuckets views metric shape read readAt request source (fun _ -> [ subject, from ]) with
                | Error refusal -> return Error(ViewCitationRefused refusal)
                | Ok read -> return read.Figures[(subject, from)]
        }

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
                | Some view when cited.Bucket.IsSome ->
                    let bucket = Option.get cited.Bucket
                    let id = view.Definition.Id

                    let request = {
                        cited.Request with
                            TableId = view.Definition.Table
                    }

                    match!
                        readBucket views metric shape read readAt request cited.Source cited.Subject cited.PeriodFrom
                    with
                    | Error check -> return check
                    | Ok figure when figure.Point.PeriodTo <> cited.PeriodTo ->
                        return
                            ViewCitationRefused(
                                ViewCitationRefusal.ReadRefused(
                                    id,
                                    sprintf
                                        "the bucket of the period grain '%s' starting %s ends %s, and the reference names %s"
                                        bucket.Grain
                                        (ViewCitation.instant cited.PeriodFrom)
                                        (ViewCitation.instant figure.Point.PeriodTo)
                                        (ViewCitation.instant cited.PeriodTo)
                                )
                            )
                    | Ok figure when figure.Members <> bucket.Members ->
                        let members = figure.Members

                        let named (periods: (DateTime * DateTime) list) =
                            periods |> List.map periodText |> String.concat ", "

                        let unnamed = members |> List.filter (fun m -> not (List.contains m bucket.Members))

                        let unsummed =
                            bucket.Members |> List.filter (fun m -> not (List.contains m members))

                        return
                            ViewCitationRefused(
                                ViewCitationRefusal.ReadRefused(
                                    id,
                                    sprintf
                                        "the bucket %s of '%s' sums %s at the table's own grain, and the reference names %s%s%s"
                                        (periodText (cited.PeriodFrom, cited.PeriodTo))
                                        (pathText cited.Subject)
                                        (named members)
                                        (named bucket.Members)
                                        (if unnamed.IsEmpty then
                                             ""
                                         else
                                             sprintf ": it does not name %s" (named unnamed))
                                        (if unsummed.IsEmpty then
                                             ""
                                         else
                                             sprintf ": it names %s, which the bucket does not sum" (named unsummed))
                                )
                            )
                    | Ok figure ->
                        let days = figure.Days

                        let inputs, count, local =
                            factsBehindRows
                                days
                                request.Metric
                                (if keepsPoints days.Pipeline then
                                     rowsWithin days cited.PeriodFrom cited.PeriodTo
                                     |> Option.map (fun (table, rowsOf) -> table, rowsOf cited.Subject)
                                 else
                                     None)

                        return
                            ViewCitationHolds {
                                Reference = reference
                                View = Option.get figure.Series.View
                                Column = request.Metric
                                Arguments = cited.Source.Arguments |> Map.toList |> List.map argumentText
                                ReadPrefix = request.SubjectPrefix
                                ReadFrom = request.PeriodFrom
                                ReadTo = request.PeriodTo
                                Subject = cited.Subject
                                PeriodFrom = cited.PeriodFrom
                                PeriodTo = cited.PeriodTo
                                Value = figure.Value
                                Rendering = figure.Rendering
                                PercentAsFraction = percentAsFraction figure.Read
                                Inputs = inputs
                                InputCount = count
                                PointLocal = local
                            }
                | Some view ->
                    let request = {
                        cited.Request with
                            TableId = view.Definition.Table
                    }

                    match! readView false views metric shape read None readAt request cited.Source with
                    | Error refusal -> return ViewCitationRefused refusal
                    | Ok read ->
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
                                |> citedPoint
                                    view.Definition.Id
                                    read
                                    series
                                    cited.Subject
                                    cited.PeriodFrom
                                    cited.PeriodTo
                            with
                            | Error check -> return check
                            | Ok(_, value, rendering) ->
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
                                        PercentAsFraction = percentAsFraction read
                                        Inputs = inputs
                                        InputCount = count
                                        PointLocal = local
                                    }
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

    /// The fact browse's view-input read through `deps` for `principal` in
    /// `scope`, with its disclosure gate asked at `surface`.
    let private inputsAt
        (deps: FactBrowseHandler.FactBrowseDeps)
        (scope: ResolvedScope)
        (principal: string)
        (surface: VectorKnowledgeTypes.FactEgressSurface)
        =
        FactBrowseHandler.viewInputs
            {
                deps with
                    Gate = FactBrowseHandler.atSurface surface deps.Gate
            }
            scope
            principal

    /// What two references must both name for one read of a table to serve
    /// them: the view and its arguments, and the drawn column, subject prefix,
    /// range and period grain of the series. A view is only ever read at the
    /// version it is registered at (`recheckWith`), so the version a reference
    /// names is no part of it.
    let private seriesNamed (cited: CitedPoint) : FactSeriesViewSource * FactSeriesQuery = cited.Source, cited.Request

    /// The days from the first bucket `cited` names of one series to the last
    /// one's end, or `None` when it names none: only buckets that series draws,
    /// each a bucket of its grain that overlaps its range, so a reference that
    /// names another widens nobody's read.
    let private daysCited (cited: CitedPoint list) : (DateTime * DateTime) option =
        let buckets =
            cited
            |> List.choose (fun c ->
                match c.Bucket with
                | Some bucket when c.PeriodFrom < c.Request.PeriodTo && c.Request.PeriodFrom < c.PeriodTo ->
                    match bucketEnd c.View bucket.Grain c.PeriodFrom with
                    | Ok until when until = c.PeriodTo -> Some(c.PeriodFrom, until)
                    | _ -> None
                | _ -> None)

        if buckets.IsEmpty then
            None
        else
            Some(buckets |> List.map fst |> List.min, buckets |> List.map snd |> List.max)

    /// The table reads of the references `referenceIds`, for one pass: the read
    /// `recheckWith` makes each of them by. References of one series
    /// (`seriesNamed`) hold a table's rows once and are each judged over the
    /// rows their own read would hold, so the disclosure gate is asked, charged
    /// and audited for each as if it had read alone.
    ///
    /// A bucket's own read, of its days, is taken from one read of the days
    /// every cited bucket of the series spans (`daysCited`). Where that read is
    /// refused, as by the ceiling on what a view's read may hold, the bucket
    /// reads its own days, so no answer turns on what else a pass cites. A
    /// refused read is held as a held one is: it refuses each reference making
    /// it in the same words.
    ///
    /// What is held is this pass's, for the reader, scope and surface `inputs`
    /// reads for. It is asked a reference at a time.
    let private sharedReads
        (inputs: FactViewInputs)
        (referenceIds: string list)
        : string -> FactViewTableRead -> Async<Result<FactSlice, string>> =
        let days =
            referenceIds
            |> List.choose parseReference
            |> List.groupBy seriesNamed
            |> List.choose (fun (series, cited) -> daysCited cited |> Option.map (fun days -> series, days))
            |> Map.ofList

        let held =
            System.Collections.Generic.Dictionary<
                (FactSeriesViewSource * FactSeriesQuery) * FactViewTableRead,
                Result<FactViewHeldSlice, string>
             >()

        let holdOnce key (hold: Async<Result<FactViewHeldSlice, string>>) = async {
            match held.TryGetValue key with
            | true, read -> return read
            | _ ->
                let! read = hold
                held[key] <- read
                return read
        }

        let judged (hold: Async<Result<FactViewHeldSlice, string>>) = async {
            match! hold with
            | Error reason -> return Error reason
            | Ok read -> return! read.Judge()
        }

        fun referenceId ->
            match parseReference referenceId with
            | None -> inputs.Read
            | Some cited ->
                let series = seriesNamed cited

                let whole read =
                    holdOnce (series, read) (inputs.ReadTogether read None)

                let bucket = cited.PeriodFrom, cited.PeriodTo

                fun read ->
                    match days.TryFind series with
                    | Some(from, until) when
                        cited.Bucket.IsSome
                        && read.Grain = FactPeriodGrain.Native
                        && (read.Slice.PeriodFrom, read.Slice.PeriodTo) = bucket
                        && (from, until) <> bucket
                        && from <= fst bucket
                        && snd bucket <= until
                        ->
                        let spanning = {
                            read with
                                Slice = {
                                    read.Slice with
                                        PeriodFrom = from
                                        PeriodTo = until
                                }
                        }

                        holdOnce
                            (series, read)
                            (async {
                                let! held = whole spanning

                                match held |> Result.map (fun held -> held.Within bucket) with
                                | Ok(Some days) -> return Ok days
                                | Ok None
                                | Error _ -> return! inputs.ReadTogether read None
                            })
                        |> judged
                    | _ -> whole read |> judged

    /// The re-read of the `view:` references `referenceIds` over `views` for
    /// one pass, by reference id: `recheckWith`'s answer for each as it is
    /// asked, from reads the references share (`sharedReads`).
    let internal recheckPass
        (views: RegisteredView list)
        (inputs: FactViewInputs)
        (clock: unit -> DateTime)
        (referenceIds: string list)
        : string -> Async<ViewCitationCheck> =
        let read = sharedReads inputs referenceIds

        fun referenceId -> recheckWith views inputs.Metric (Some inputs.Shape) (read referenceId) (clock ()) referenceId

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
            let inputs = inputsAt deps scope principal surface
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
          interface IViewCitationPassKind with
              member _.Pass(scope, principal, surface, referenceIds) =
                  recheckPass views (inputsAt deps scope principal surface) deps.Clock referenceIds
        }

    /// The view a series at a coarser period grain reads and that grain, or
    /// why no bucket of it is cited, known before anything is read: a series
    /// of a table, one at the table's own periods, a grain with no buckets, or
    /// a range that cuts a bucket, in the words the chart read refuses it in.
    let private bucketSource (request: FactSeriesQuery) : Result<FactSeriesViewSource * string, string> =
        let grain = FactPeriodGrain.ofRequest request.Grain

        match request.View with
        | None -> Error(sprintf "The series reads table '%s', not a view; cite its facts by id." request.TableId)
        | Some _ when grain = FactPeriodGrain.Native ->
            Error
                "The series is read at its table's own periods: cite its point by the reference ViewRegistry.citationOf mints."
        | Some source when not (List.contains grain FactPeriodGrain.all) ->
            Error(ViewCitation.describe (sumsNoBuckets source.ViewId grain))
        | Some source ->
            FactPeriodGrain.check request.Grain request.PeriodFrom request.PeriodTo
            |> Result.map (fun grain -> source, grain)

    /// The `view:` reference to the bucket starting `from` of `subject`, read
    /// as `figure`, or the reason it has none.
    let private bucketReference
        (request: FactSeriesQuery)
        (source: FactSeriesViewSource, grain: string)
        (subject: string list, from: DateTime)
        (figure: Result<BucketFigure, ViewCitationCheck>)
        : Result<string, string> =
        match figure with
        | Error(ViewCitationRefused refusal) -> Error(ViewCitation.describe refusal)
        | Error(ViewCitationWithheld policyRef) ->
            Error(
                sprintf
                    "The bucket of '%s' starting %s holds a period withheld under '%s', and a withheld figure is never citable."
                    (pathText subject)
                    (ViewCitation.instant from)
                    policyRef
            )
        | Error(ViewCitationHolds _ | ViewCitationMoved _) ->
            Error "The bucket could not be read again as it was cited."
        | Ok figure ->
            Ok(
                ViewCitation.ReferenceKind
                + ":"
                + referenceId
                    (Option.get figure.Series.View)
                    source
                    request.Metric
                    request.SubjectPrefix
                    (request.PeriodFrom, request.PeriodTo)
                    subject
                    (figure.Point.PeriodFrom, figure.Point.PeriodTo)
                    (Some {
                        Grain = grain
                        Members = figure.Members
                    })
            )

    /// The `view:` reference a narrative cites a bucket of a series read at a
    /// coarser period grain by: the bucket of `request`'s grain starting
    /// `bucket`, at `subject`, on the series `request` reads through the view
    /// it names. It reads, through `deps` for `principal` in `scope` with the
    /// disclosure gate asked at `surface`, the bucket at its grain and the
    /// periods it summed at the table's own grain, and names the view and its
    /// version, the column, the read, the subject, the grain, those periods
    /// and the arguments. The grounding gate reads both again. A range that
    /// does not start and end on the grain's buckets, a metric that does not
    /// add up, a bucket holding a withheld period, a bucket with no number and
    /// a point at the table's own periods (cited by `citationOf`) are refused
    /// by name. A period the bucket holds no row for is not named.
    /// Each call makes both reads: `bucketCitations` cites every bucket of the
    /// series from one pair of them.
    let bucketCitation
        (views: RegisteredView list)
        (deps: FactBrowseHandler.FactBrowseDeps)
        (scope: ResolvedScope)
        (principal: string)
        (surface: VectorKnowledgeTypes.FactEgressSurface)
        (request: FactSeriesQuery)
        (subject: string list)
        (bucket: DateTime)
        : Async<Result<string, string>> =
        async {
            match bucketSource request with
            | Error reason -> return Error reason
            | Ok(source, grain) ->
                let inputs = inputsAt deps scope principal surface

                let! figure =
                    readBucket
                        views
                        inputs.Metric
                        (Some inputs.Shape)
                        inputs.Read
                        (deps.Clock())
                        request
                        source
                        subject
                        bucket

                return bucketReference request (source, grain) (subject, bucket) figure
        }

    /// One point of a series read at a coarser period grain, and how a
    /// narrative cites it.
    type BucketPointCitation = {
        /// The point, as the series draws it.
        Point: FactSeriesPoint
        /// Its `view:` reference, or the reason it has none.
        Reference: Result<string, string>
    }

    /// A series read at a coarser period grain, with each of its points cited.
    type BucketCitations = {
        /// The series the references cite, as a page draws it.
        Series: FactSeries
        /// Each point of the series, in its order.
        Points: BucketPointCitation list
    }

    /// `bucketCitations` over the view-input read `inputs` at `readAt`, taken
    /// as a value so a test can bound and count the reads.
    let internal bucketCitationsWith
        (views: RegisteredView list)
        (inputs: FactViewInputs)
        (readAt: DateTime)
        (request: FactSeriesQuery)
        : Async<Result<BucketCitations, string>> =
        async {
            match bucketSource request with
            | Error reason -> return Error reason
            | Ok(source, grain) ->
                let bucketOf (point: FactSeriesPoint) = point.SubjectPath, point.PeriodFrom

                let! read =
                    readBuckets views inputs.Metric (Some inputs.Shape) inputs.Read readAt request source (fun series ->
                        series.Points |> List.map bucketOf)

                return
                    read
                    |> Result.mapError ViewCitation.describe
                    |> Result.map (fun read -> {
                        Series = read.Drawn
                        Points =
                            read.Drawn.Points
                            |> List.map (fun point -> {
                                Point = point
                                Reference =
                                    bucketReference
                                        request
                                        (source, grain)
                                        (bucketOf point)
                                        read.Figures[bucketOf point]
                            })
                    })
        }

    /// The series `request` reads through the view it names at a coarser
    /// period grain, with the `view:` reference of every point, each the text
    /// `bucketCitation` returns for its subject and bucket, or the reason that
    /// call gives for refusing it. A refused point refuses no other.
    ///
    /// It makes two view reads whatever the number of subjects and buckets,
    /// through `deps` for `principal` in `scope` with the disclosure gate
    /// asked at `surface`: the series at its grain, and the periods its
    /// buckets summed at the table's own grain, from the first cited bucket's
    /// start to the last one's end. A point is refused in its own place; with
    /// none left to cite the second read is not made. The gate is asked, and
    /// audits, once per read of each table, so the call writes the rows of two
    /// reads and not of two per point.
    ///
    /// What refuses a whole read is answered once, for the series: no view, a
    /// view not declared, the table's own grain, a range that does not start
    /// and end on the grain's buckets, a metric that does not add up, a series
    /// over its point cap, or a read over the server's ceiling on what a
    /// view's read holds. The second read holds every bucket's periods at once,
    /// so it can pass that ceiling where the read of one bucket would not: the
    /// call is then refused, naming the ceiling, and never falls back to a
    /// read per bucket. Narrow the range or the subject prefix. The cap on a
    /// view's result is held to one bucket at a time, as `bucketCitation` holds
    /// it.
    let bucketCitations
        (views: RegisteredView list)
        (deps: FactBrowseHandler.FactBrowseDeps)
        (scope: ResolvedScope)
        (principal: string)
        (surface: VectorKnowledgeTypes.FactEgressSurface)
        (request: FactSeriesQuery)
        : Async<Result<BucketCitations, string>> =
        bucketCitationsWith views (inputsAt deps scope principal surface) (deps.Clock()) request

    /// `bucketCitations` over the views a composition registered, for a caller
    /// that holds no view list of its own. `withCitations` registers it.
    ///
    /// GP 12 audit: identity by value, async at the boundary, no callbacks, no
    /// state between calls.
    type IViewBucketCitations =
        /// The series `request` reads at its coarser period grain for
        /// `principal` in `scope`, every read judged at `surface`, with each
        /// point's `view:` reference or the reason it has none; or the refusal
        /// of the whole read.
        abstract Cite:
            scope: ResolvedScope *
            principal: string *
            surface: VectorKnowledgeTypes.FactEgressSurface *
            request: FactSeriesQuery ->
                Async<Result<BucketCitations, string>>

    /// `Some` service when the container held one.
    let private held<'T> (service: obj) : 'T option =
        match service with
        | :? 'T as found -> Some found
        | _ -> None

    /// The fact browse's dependencies as a composition holds them, which the
    /// services `withCitations` registers share.
    type private ComposedBrowse = {
        Deps: FactBrowseHandler.FactBrowseDeps
    }

    /// **Adds** the `view:` reference kind over `views` (`registerOrRefuse`'s
    /// views), so a grounded narrative may cite a figure read through a
    /// declared view and the grounding gate reads it again for the narrative's
    /// reader; and `IViewBucketCitations`, which cites every bucket of a
    /// coarser-grain series over those views. With no fact store composed, or
    /// no view, it changes nothing; a second `view` kind is refused.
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
                            .AddSingleton<ComposedBrowse>(fun (sp: IServiceProvider) -> {
                                Deps = {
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
                            })
                            .AddSingleton<IViewCitationKind>(fun (sp: IServiceProvider) ->
                                citations views (sp.GetRequiredService<ComposedBrowse>()).Deps)
                            .AddSingleton<IViewBucketCitations>(fun (sp: IServiceProvider) ->
                                let deps = (sp.GetRequiredService<ComposedBrowse>()).Deps

                                { new IViewBucketCitations with
                                    member _.Cite(scope, principal, surface, request) =
                                        bucketCitations views deps scope principal surface request
                                })
                            .AddSingleton<ICitableReferenceKind>(fun (sp: IServiceProvider) ->
                                sp.GetRequiredService<IViewCitationKind>() :> ICitableReferenceKind)))
                app