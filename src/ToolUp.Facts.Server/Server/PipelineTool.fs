// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

namespace ToolUp.Facts

open System
open System.Globalization
open System.Reflection
open System.Text.Json
open ToolUp.Platform
open ToolUp.Platform.VectorKnowledgeTypes
open ToolUp.Platform.Infra

// ─── evaluate_pipeline ───────────────────────────────────────────────
//
// The assistant computes over a gated fact slice with a `Fuaran.Compute`
// pipeline it writes, and never a number it types. The executor:
//
//   1. reads the request, refusing a malformed one by name;
//   2. decodes the pipeline step by step, refusing a malformed step naming
//      its position, and refuses a step that reads another source (`join`,
//      `union`, `intersect`, `except`), names a parameter or reads the clock:
//      the slice is the only source and nothing is bound. Where the deployment
//      registered a pipeline profile (`PipelineProfile`), the pipeline is first
//      read against it, and a `join` its relation check admits is the one
//      other source: the joined fact table is read through the same gated
//      slice read, and its columns enter the lineage under their own names;
//   3. reads the slice through the fact browse's view-slice read
//      (`FactBrowseHandler.querySlice`) under the caller's resolved scope and
//      principal, with the gate asked at the TOOL-RESULT door. The read checks
//      the cell cap before the gate and the gate judges every cell before the
//      slice is encoded, so the executor never builds a table from ungated
//      facts. A slice with no fact, or with every cell withheld, is refused:
//      a principal the policy denies gets a refusal, not an empty table;
//   4. walks the pipeline statically against the slice's schema
//      (`SchemaWalk`): a step reading a column its input does not have, or
//      leaving output columns the walk cannot name, is refused by name;
//   5. bounds what each seeded step (`kmeans`, `bootstrap`) would read, then
//      evaluates the pipeline with `DataFrame.evalPrepared` over the prepared
//      slice, with no source resolver;
//   6. applies the withheld rule (below), bounds the result by the slice's
//      cell cap, hashes the pipeline and answers the result record.
//
// The tool is the first instance of the spec-tool door (`SpecTool`): the
// argument parse, the slice arguments, the gated slice read, the empty and
// all-withheld refusals, the cap, the refusal framing and the assertion write
// are the door's; the pipeline decode, the profile and preflight checks, the
// schema walk, the lineage, the withheld rule and the evaluation are this
// tool's (`specToolUnder`).
//
// **The withheld rule.** A withheld cell is a null the evaluator would
// otherwise skip, so a sum over it is a partial sum wearing the whole's
// label. The walk derives every output column's LINEAGE — the slice columns
// its values depend on — and every output column whose lineage reads a
// metric with any withheld cell in the slice is withheld: its cells are null
// in the result, and the result reports it with the count by policy. The
// lineage is conservative by construction:
//
//   - a value column reads the columns its expression, aggregate or window
//     names, through every earlier step that produced them;
//   - a step that decides WHICH rows survive (`filter`, `distinct`, a
//     `groupBy`'s keys, a `limit` after a `sort`) adds the columns it read to
//     the lineage of every column after it, because a list of the subjects
//     whose revenue exceeds a threshold is partial when one revenue is
//     withheld, whichever column shows it;
//   - a figure a seeded step draws reads every column the step reads for it,
//     and what decided the rows and their order, because the draws walk the
//     rows in order; a column restating the step's own literals (`replicate`,
//     `seed`, a centre's number) reads only what decided the rows;
//   - a column the walk cannot attribute reads every slice column.
//
// A metric reads as withheld through its value column and its rendering
// column; its fact ids, periods, freshness and ranking positions are the
// existence-level facts every slice read already serves.
//
// **What the model reads** (`summary`): the shape, the result's column names
// and the withheld report — never a cell value. The values are the block's,
// which the user sees: a figure restated in the model's prose has no fact
// id, so the tool description says to present the result and never retype it.

/// The `evaluate_pipeline` AI tool: its definition, and the executor over the
/// fact browse's view-slice read.
[<RequireQualifiedAccess>]
module PipelineTool =

    open Fuaran.Core
    open Fuaran.Compute

    /// The tool's name.
    [<Literal>]
    let Name = "evaluate_pipeline"

    /// The `Computed` operation id every fact asserted from a pipeline
    /// carries: the identity a derived metric's `ProducingOperation` names,
    /// and a declassification routine is registered under.
    [<Literal>]
    let OperationId = "fuaran.compute.pipeline"

    /// The version of the evaluator a pipeline runs under: the
    /// `Fuaran.Compute.DataFrame` package version.
    let ComputeVersion: string =
        let assembly = typeof<Transform>.Assembly

        match assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>() with
        | null -> string (assembly.GetName().Version)
        | attribute -> attribute.InformationalVersion.Split('+').[0]

    // ── The definition ────────────────────────────────────────────

    let private parameters: ToolParameterSchema list =
        SpecTool.sliceParameters
        @ [
            ToolSchema.parameter
                "pipeline"
                "The computation: a JSON array of transform steps, each an object tagged by \"$type\"."
                true
                (ToolSchema.arrayOf (ToolSchema.objectOf []))
        ]

    let private description =
        "Compute over the deployment's verified facts without typing a number. Name one fact table, a period range and optionally a subject path prefix and a metric set: the server reads that slice under the disclosure gate and evaluates your pipeline over it. The slice has one row per subject and period, with the columns row, subject and subject_path, then one column per level of the table's subject hierarchy from the root down to the table's own level (named by the level, holding that level's member id: filter or group by it rather than parsing subject_path), then period_from, period_to and period_label, then for each metric m the columns m (the value), m/fact_id, m/as_of, m/freshness, m/rendering, m/withheld, m/rank_desc and m/rank_asc. The pipeline is a JSON array of Fuaran.Compute transform steps, each tagged by \"$type\": filter, project, derive, groupBy (with aggregates sum, mean, min, max, count, median, stddev, first, last, countDistinct), window, unpivot, sort, distinct and limit, with expressions over columns by name and literal constants. The slice is the only source, so join, union, intersect and except are refused; so is pivot, whose columns the data would name, and so are parameters and now. The table, metric and level ids come from the deployment's standing context (the fact tables its modules declared); use ids given in the conversation or system context, since this tool cannot list them. A malformed step, an unknown column or a result over the cap is refused by name: repair it from the message. An output column computed from a metric with a withheld cell in the slice is withheld, with its count: narrow the slice to a region with none and evaluate again. The result tells you its shape, its columns and what was withheld, and carries none of its values: its figures are shown to the user in the result block and are never retyped, so present the block and state no number from it."

    /// The tool's declaration: server-resident (the result is the server's
    /// evaluation of a read the server made), on both surfaces, declaring
    /// `ReadFacts` only, under the fact store's reserved source.
    let definition: AIToolDefinition = {
        Name = Name
        Description = description
        Parameters = parameters
        SourceModule = FactEvents.SourceModule
        EmitsActions = None
        Location = ServerResident
        Surface = Both
        IsLiveInterface = false
        ResultBudget = DefaultResultBudget
        Effects = ToolEffectDeclaration.readFacts
    }

    /// The argument asking that a result column be asserted as facts.
    [<Literal>]
    let AssertArgument = "assert"

    let private assertParameter: ToolParameterSchema =
        ToolSchema.parameter
            AssertArgument
            "Assert one numeric column of the result as facts, so a figure you then quote has a fact id and verifies. Omit to evaluate only. Each result row must be one subject: group by subject (or subject_path) so the rows name subjects."
            false
            (ToolSchema.objectOf [
                ToolSchema.field "column" "The result column whose values are asserted." true ToolSchema.text
                ToolSchema.field
                    "as_metric"
                    "The registered derived metric the values are facts of."
                    true
                    ToolSchema.text
                ToolSchema.field
                    "level"
                    "The hierarchy level the result's subject key names: the fact table's level."
                    true
                    ToolSchema.text
            ])

    /// The declaration a deployment composing derived assertions offers: the
    /// `assert` argument, and the write it may make into the fact store
    /// declared beside the read.
    let definitionWithAssertions: AIToolDefinition = {
        definition with
            Description =
                description
                + " With the assert argument, the server also asserts one numeric column as facts of a registered derived metric, one per subject row, each naming the facts it was computed from, and answers their fact ids and renderings: quote an asserted figure by its rendering."
            Parameters = parameters @ [ assertParameter ]
            Effects = ToolEffectDeclaration.declare [ ReadFacts; ComputeFacts; WriteState FactEvents.SourceModule ]
    }

    // ── The request ───────────────────────────────────────────────

    /// The request `root` names: the door's slice arguments and the pipeline,
    /// carried as the arguments wrote it.
    let private requestOfRoot (root: JsonElement) : Result<PipelineToolRequest, PipelineRefusal> =
        let pipeline =
            match root.TryGetProperty "pipeline" with
            | true, v when v.ValueKind = JsonValueKind.Array -> Ok(v.GetRawText())
            | _ -> Error(PipelineRefusal.MalformedArguments "'pipeline' is required: a JSON array of transform steps")

        match SpecTool.sliceOf root |> Result.mapError PipelineRefusal.ofDoor, pipeline with
        | Ok slice, Ok pipeline ->
            Ok {
                TableId = slice.TableId
                PeriodFrom = slice.PeriodFrom
                PeriodTo = slice.PeriodTo
                PathPrefix = slice.SubjectPrefix
                Metrics = slice.Metrics
                Pipeline = pipeline
            }
        | Error e, _
        | _, Error e -> Error e

    /// The request the tool's arguments name. The pipeline is carried as the
    /// arguments wrote it; `answerWith` re-encodes it canonically.
    let requestOf (argsJson: string) : Result<PipelineToolRequest, PipelineRefusal> =
        SpecTool.parse argsJson
        |> Result.mapError PipelineRefusal.ofDoor
        |> Result.bind requestOfRoot

    let private assertionOfRoot (root: JsonElement) : Result<PipelineAssertionRequest option, PipelineRefusal> =
        match root.TryGetProperty AssertArgument with
        | false, _ -> Ok None
        | true, v when v.ValueKind = JsonValueKind.Null -> Ok None
        | true, v when v.ValueKind = JsonValueKind.Object ->
            let member' (name: string) =
                match SpecTool.textOf name v with
                | Ok text -> Ok text
                | Error _ ->
                    Error(PipelineRefusal.MalformedAssertion(sprintf "'%s' is required: a non-empty string" name))

            match member' "column", member' "as_metric", member' "level" with
            | Ok column, Ok metric, Ok level ->
                Ok(
                    Some {
                        Column = column
                        AsMetric = metric
                        Level = level
                    }
                )
            | Error e, _, _
            | _, Error e, _
            | _, _, Error e -> Error e
        | true, _ ->
            Error(PipelineRefusal.MalformedAssertion "it must be an object naming 'column', 'as_metric' and 'level'")

    /// The assertion the arguments ask for, when they carry the `assert`
    /// argument. Arguments that are not a JSON object carry none; `requestOf`
    /// refuses them.
    let assertionOf (argsJson: string) : Result<PipelineAssertionRequest option, PipelineRefusal> =
        match SpecTool.parse argsJson with
        | Ok root -> assertionOfRoot root
        | Error _ -> Ok None

    // ── The pipeline, step by step ────────────────────────────────

    /// The pipeline's steps, each decoded at its position: a malformed step
    /// is refused naming its 1-based position.
    let decode (pipeline: string) : Result<Transform list, PipelineRefusal> =
        match Canonical.read pipeline with
        | Error e -> Error(PipelineRefusal.MalformedPipeline(None, e.Message))
        | Ok(JArr steps) ->
            let rec go (i: int) (acc: Transform list) (rest: JVal list) =
                match rest with
                | [] -> Ok(List.rev acc)
                | step :: rest ->
                    match DataFrameCodec.decodeTransform step with
                    | Ok t -> go (i + 1) (t :: acc) rest
                    | Error e -> Error(PipelineRefusal.MalformedPipeline(Some i, ColumnCodec.errorString e))

            go 1 [] steps
        | Ok _ -> Error(PipelineRefusal.MalformedPipeline(None, "it is not a JSON array"))

    /// The verb name a refusal cites for a step that reads another source.
    let private otherSource (step: Transform) : string option =
        match step with
        | Join _ -> Some "join"
        | Union _ -> Some "union"
        | Intersect _ -> Some "intersect"
        | Except _ -> Some "except"
        // A prediction scores against a model read from a named source (its
        // training rows or a coefficient table), never from the slice alone.
        | Predict _ -> Some "predict"
        | Filter _
        | Project _
        | Derive _
        | GroupBy _
        | Window _
        | Pivot _
        | Unpivot _
        | Sort _
        | Distinct
        | Limit _
        | Define _
        | Fit _
        | KMeans _
        | Bootstrap _ -> None

    /// The refusals decided by the pipeline alone, before anything is read:
    /// another source, a parameter, the clock. A join the profile's relation
    /// check admitted (`joined`), and a prediction over the request's own
    /// table where the profile's model switch is on (`models`), are the other
    /// sources read.
    let private preflight (joined: bool) (models: bool) (pipeline: Transform list) : Result<unit, PipelineRefusal> =
        pipeline
        |> List.mapi (fun i step -> i + 1, step)
        |> List.tryPick (fun (i, step) ->
            match otherSource step with
            | Some verb ->
                match step with
                | Join _ when joined -> None
                | Predict _ when models -> None
                | _ -> Some(PipelineRefusal.NamedSource(i, verb))
            | None ->
                match Transform.paramsOf [ step ] with
                | [] when Transform.usesNow [ step ] -> Some(PipelineRefusal.UnpinnedClock i)
                | [] -> None
                | names -> Some(PipelineRefusal.UnboundParameter(i, names)))
        |> function
            | Some refusal -> Error refusal
            | None -> Ok()

    // ── Lineage ───────────────────────────────────────────────────

    /// The columns an expression reads. Total over the closed `ColExpr`
    /// union: a case the algebra gains is a compile error here, never a
    /// column silently left out of a lineage.
    let rec private exprColumns (e: ColExpr) : string list =
        match e with
        | Col name -> [ name ]
        | Lit _
        | Param _
        | Now _ -> []
        | Binary(_, a, b)
        | Quotient(a, b, _) -> exprColumns a @ exprColumns b
        | Not a
        | IsNull a
        | InParam(a, _)
        | Cast(_, a)
        | Rounded(a, _)
        | Convert(a, _) -> exprColumns a
        | Coalesce xs
        | ApplyFn(_, xs) -> List.collect exprColumns xs
        | Case(cases, otherwise) ->
            (cases |> List.collect (fun (w, t) -> exprColumns w @ exprColumns t))
            @ exprColumns otherwise
        | InList(a, items) -> List.collect exprColumns (a :: items)
        | Interpolate(a, _, _, _)
        | InterpolateParam(a, _, _, _)
        | InterpolateBound(a, _, _, _, _) -> exprColumns a
        // A parameter read reads no column. A call reaches here only as its
        // arguments: `walk` expands every call to its body (`FnDef.expand`)
        // before any lineage is read, so the body's own reads are attributed
        // through the expansion.
        | Arg _ -> []
        | Call(_, args) -> List.collect exprColumns args

    /// True when a window function reads its `Of` column; a ranking reads only
    /// its keys.
    let private readsSource (fn: WindowFn) : bool =
        match fn with
        | RowNumber
        | Rank
        | DenseRank
        | CompetitionRank
        | NTile _ -> false
        | Lag
        | Lead
        | CumulSum
        | RollingMean
        | CumulMax
        | CumulMin
        | RollingSum -> true

    /// The columns of its input a step reads.
    let private stepReads (step: Transform) : string list =
        match step with
        | Filter e
        | Derive(_, e) -> exprColumns e
        | Project pairs -> List.map fst pairs
        | GroupBy(keys, aggs) -> keys @ (aggs |> List.map _.Of)
        | Window spec ->
            spec.PartitionBy
            @ (spec.OrderBy |> List.map fst)
            @ (if readsSource spec.Fn then [ spec.Of ] else [])
        | Pivot spec -> spec.Index @ [ spec.On; spec.Values ]
        | Unpivot(ids, values) -> ids @ values
        | Sort keys -> keys |> List.choose (fst >> Slot.tryLit)
        | Fit spec ->
            spec.Response :: spec.GroupBy
            @ Option.toList spec.Weights
            @ (FitSpec.exprs spec |> List.collect exprColumns)
        | KMeans spec -> spec.GroupBy @ (KMeansSpec.exprs spec |> List.collect exprColumns)
        | Bootstrap spec ->
            spec.GroupBy
            @ Option.toList spec.Cluster
            @ (spec.Aggregates |> List.collect Agg.reads)
        | Join(_, on, _) -> List.map fst on
        | Distinct
        | Limit _
        | Define _
        | Predict _
        | Union _
        | Intersect _
        | Except _ -> []

    /// What the walk knows between steps: each column's lineage (the slice
    /// columns its values depend on), the slice columns the surviving ROW SET
    /// depends on, and those the row ORDER depends on.
    type private Lineage = {
        Columns: Map<string, Set<string>>
        Rows: Set<string>
        Order: Set<string>
    }

    /// The lineage name of column `column` of a joined fact table: a column a
    /// lineage reads from a joined table is named apart from the request
    /// table's own column of the same name.
    let internal joinedColumn (table: string) (column: string) : string = table + "::" + column

    /// The column a clustering's `assignments` add to its input.
    [<Literal>]
    let private ClusterColumn = "cluster"

    /// One step's lineage, given the output columns the schema walk names
    /// before and after it. `all` is every column of every slice read — the
    /// lineage of a column the rules below do not attribute — and `joined`
    /// each joined table's schema, by id.
    let private lineageAfter
        (all: Set<string>)
        (joined: Map<string, Schema>)
        (before: string list)
        (outputs: string list)
        (lineage: Lineage)
        (step: Transform)
        : Lineage =
        let of' (name: string) =
            lineage.Columns.TryFind name |> Option.defaultValue all

        let ofMany (names: string list) = names |> List.map of' |> Set.unionMany

        // The table a seeded step answers: its keys keep their own lineage, a
        // column of `restated` holds the step's own literals and reads only
        // what decided the rows, and every other column reads `drawn` of it
        // and, because the draws walk the rows and the groups in the order
        // they stand, whatever decided that order.
        let seededTable (keys: string list) (restated: string list) (drawn: string -> Set<string>) =
            let byKeys = ofMany keys

            let read (name: string) =
                if List.contains name keys then of' name
                elif List.contains name restated then Set.empty
                else Set.unionMany [ drawn name; byKeys; lineage.Order ]

            outputs |> List.map (fun name -> name, read name) |> Map.ofList,
            Set.union lineage.Rows byKeys,
            lineage.Order

        let (produced: Map<string, Set<string>>), (rows: Set<string>), (order: Set<string>) =
            match step with
            | Filter e -> lineage.Columns, Set.union lineage.Rows (ofMany (exprColumns e)), lineage.Order
            | Project pairs ->
                pairs |> List.map (fun (source, out) -> out, of' source) |> Map.ofList, lineage.Rows, lineage.Order
            | Derive(name, e) -> lineage.Columns.Add(name, ofMany (exprColumns e)), lineage.Rows, lineage.Order
            | GroupBy(keys, aggs) ->
                let byKeys = ofMany keys

                (keys |> List.map (fun k -> k, of' k))
                @ (aggs |> List.map (fun a -> a.Name, Set.union (of' a.Of) byKeys))
                |> Map.ofList,
                Set.union lineage.Rows byKeys,
                lineage.Order
            | Window spec ->
                lineage.Columns.Add(spec.As, Set.unionMany [ ofMany (stepReads step); lineage.Order; lineage.Rows ]),
                lineage.Rows,
                lineage.Order
            | Unpivot(ids, values) ->
                let read = ofMany values

                (ids |> List.map (fun k -> k, of' k)) @ [ "variable", read; "value", read ]
                |> Map.ofList,
                lineage.Rows,
                lineage.Order
            | Sort _ -> lineage.Columns, lineage.Rows, Set.union lineage.Order (ofMany (stepReads step))
            | Limit _ -> lineage.Columns, Set.union lineage.Rows lineage.Order, lineage.Order
            | Distinct ->
                lineage.Columns, Set.union lineage.Rows (lineage.Columns |> Map.values |> Set.unionMany), lineage.Order
            | Define _ -> lineage.Columns, lineage.Rows, lineage.Order
            // A join of a fact table read through the gate: the keys of both
            // sides decide which rows survive and which right row each left
            // row meets, so they join the row lineage; a right column reads
            // its own joined column, under the name the evaluator gives it.
            | Join(Ref table, on, how) when joined.ContainsKey table ->
                let keys =
                    Set.union (ofMany (List.map fst on)) (on |> List.map (snd >> joinedColumn table) |> Set.ofList)

                let right =
                    match how with
                    | Semi
                    | Anti -> []
                    | Inner
                    | Left
                    | Right
                    | Outer ->
                        let names = joined[table] |> List.map _.Name

                        List.zip (DataFrame.joinRightNames before names) names
                        |> List.map (fun (out, name) -> out, Set.singleton (joinedColumn table name))

                (lineage.Columns, right)
                ||> List.fold (fun acc (name, read) -> acc.Add(name, read)),
                Set.union lineage.Rows keys,
                lineage.Order
            // Every feature of every row of a group decides its clustering
            // together: a row's cluster, and a centre, its size and its spread.
            // A row's other columns are carried unchanged.
            | KMeans spec ->
                let clustered = ofMany (stepReads step)

                match spec.Output with
                | KMeansOutput.Assignments ->
                    lineage.Columns.Add(ClusterColumn, Set.unionMany [ clustered; lineage.Order; lineage.Rows ]),
                    lineage.Rows,
                    lineage.Order
                | KMeansOutput.Centres -> seededTable spec.GroupBy [ ClusterColumn ] (fun _ -> clustered)
                | KMeansOutput.Summary -> seededTable spec.GroupBy [ "k"; "restarts"; "seed" ] (fun _ -> clustered)
            // A replicate's aggregate reads its own columns and the units
            // drawn; a summary's figures hold every aggregate's in one column.
            | Bootstrap spec ->
                let units = ofMany (Option.toList spec.Cluster)

                match spec.Output with
                | BootstrapOutput.Replicates ->
                    seededTable spec.GroupBy [ "replicate" ] (fun name ->
                        spec.Aggregates
                        |> List.filter (fun a -> a.Name = name)
                        |> List.collect Agg.reads
                        |> ofMany
                        |> Set.union units)
                | BootstrapOutput.Summary -> seededTable spec.GroupBy [ "aggregate" ] (fun _ -> ofMany (stepReads step))
            // A fit pools its rows into one model per group, and a prediction
            // scores against a model: neither output is attributed column by
            // column, so every column reads every slice column.
            | Fit _
            | Predict _
            | Pivot _
            | Join _
            | Union _
            | Intersect _
            | Except _ -> Map.empty, all, all

        {
            Columns =
                outputs
                |> List.map (fun name -> name, produced.TryFind name |> Option.defaultValue all)
                |> Map.ofList
            Rows = rows
            Order = order
        }

    /// The pipeline with every defined function expanded inline, as the
    /// evaluator reads it, each step beside the 1-based position it was
    /// written at: expansion removes each `define` step and keeps the rest in
    /// order.
    let private expandedSteps (pipeline: Transform list) : Result<(int * Transform) list, PipelineRefusal> =
        match FnDef.expand pipeline with
        | Error e -> Error(PipelineRefusal.EvaluationFailed(DataFrame.errorString e))
        | Ok expanded ->
            let positions =
                pipeline
                |> List.indexed
                |> List.choose (fun (i, step) ->
                    match step with
                    | Define _ -> None
                    | _ -> Some(i + 1))

            Ok(List.zip positions expanded)

    /// The static walk: each step's reads checked against the columns its input
    /// has (and a join's right keys against the joined table's), the output
    /// kept nameable, and the lineage of every output column — its own lineage
    /// joined with what decided the row set. `joined` is each joined table's
    /// schema, by id: the only sources a `Ref` resolves to.
    let private walk
        (schema: Schema)
        (joined: Map<string, Schema>)
        (pipeline: Transform list)
        : Result<Map<string, Set<string>>, PipelineRefusal> =
        let all =
            joined
            |> Map.toList
            |> List.collect (fun (table, fields) -> fields |> List.map (fun f -> joinedColumn table f.Name))
            |> Set.ofList
            |> Set.union (schema |> List.map _.Name |> Set.ofList)

        let start = {
            Columns = schema |> List.map (fun f -> f.Name, Set.singleton f.Name) |> Map.ofList
            Rows = Set.empty
            Order = Set.empty
        }

        // A join's right key the joined table does not have, with its columns.
        let rightKeyMissing (step: Transform) : (string * string list) option =
            match step with
            | Join(Ref table, on, _) ->
                joined.TryFind table
                |> Option.bind (fun fields ->
                    let names = fields |> List.map _.Name

                    on
                    |> List.map snd
                    |> List.tryFind (fun k -> not (List.contains k names))
                    |> Option.map (fun k -> k, names))
            | _ -> None

        let rec go (knowledge: SchemaKnowledge) (lineage: Lineage) (rest: (int * Transform) list) =
            match rest with
            | [] -> Ok(lineage.Columns |> Map.map (fun _ read -> Set.union read lineage.Rows))
            | (i, step) :: rest ->
                let available = SchemaWalk.names knowledge

                match
                    stepReads step |> List.tryFind (fun c -> not (SchemaWalk.has c knowledge)), rightKeyMissing step
                with
                | Some missing, _ -> Error(PipelineRefusal.UnknownColumn(i, missing, available))
                | None, Some(missing, names) -> Error(PipelineRefusal.UnknownColumn(i, missing, names))
                | None, None ->
                    let after = SchemaWalk.ofTransform joined.TryFind knowledge step

                    match SchemaWalk.reason after with
                    | Some reason -> Error(PipelineRefusal.OpenSchema(i, reason))
                    | None -> go after (lineageAfter all joined available (SchemaWalk.names after) lineage step) rest

        // A call's lineage is its body's, so the walk reads the expansion.
        expandedSteps pipeline |> Result.bind (go (SchemaWalk.ofSchema schema) start)

    /// Every output column's lineage over `schema`: the slice columns its
    /// values, and the rows it is computed over, depend on.
    let internal lineageOf
        (schema: Schema)
        (pipeline: Transform list)
        : Result<Map<string, Set<string>>, PipelineRefusal> =
        walk schema Map.empty pipeline

    /// Every output column's lineage over the slice of table `tableId`
    /// (`schema`) and the slices of the tables it joins (`joined`, by id, each
    /// column named `joinedColumn`), as the evaluation reads it: a prediction
    /// over the table's own rows resolves it as a source too.
    let internal lineageJoined
        (tableId: string)
        (schema: Schema)
        (joined: Map<string, Schema>)
        (pipeline: Transform list)
        : Result<Map<string, Set<string>>, PipelineRefusal> =
        let predicts =
            pipeline
            |> List.exists (function
                | Predict _ -> true
                | _ -> false)

        let sources =
            if joined.ContainsKey tableId || not predicts then
                joined
            else
                joined.Add(tableId, schema)

        walk schema sources pipeline

    /// Every column name a step of the pipeline reads from its input, with
    /// every defined function expanded as the walk expands it: each must be
    /// present where the step reads it, whether or not an output depends on
    /// it.
    let internal namesRead (pipeline: Transform list) : Result<string list, PipelineRefusal> =
        expandedSteps pipeline
        |> Result.map (List.collect (snd >> stepReads) >> List.distinct)

    /// The pipeline cut to its output columns `columns`, with every defined
    /// function expanded as the walk expands it. Every step that decides which
    /// rows survive, or in what order, is kept; a step that only produces a
    /// column no kept step and no column of `columns` reads is dropped, and a
    /// projection or a grouping keeps only the columns read after it. A seeded
    /// step is kept as written wherever its figures are read, since it draws
    /// for every aggregate alike. A step whose outputs are not attributed
    /// column by column (a distinct, a pivot, an unpivot, a fit, a prediction,
    /// a set operation, a join of anything but a table of `joined`) keeps
    /// every step before it whole. So the cut computes each column of
    /// `columns` exactly as the pipeline does; whether it reads them through
    /// the same lineage is the caller's check (`lineageJoined`).
    let internal cutTo
        (columns: string list)
        (joined: string list)
        (pipeline: Transform list)
        : Result<Transform list, PipelineRefusal> =
        // Backwards, carrying what the steps after this one read: `None` once
        // a step has read every column before it.
        let cutStep (step: Transform) (needed: Set<string> option, kept: Transform list) =
            let reads (step: Transform) = Set.ofList (stepReads step)
            let keep (before: Set<string> option) = before, step :: kept

            let reading (needed: Set<string>) =
                keep (Some(Set.union needed (reads step)))

            match needed with
            | None -> keep None
            | Some needed ->
                match step with
                | Derive(name, _) when not (needed.Contains name) -> Some needed, kept
                | Window spec when not (needed.Contains spec.As) -> Some needed, kept
                | KMeans spec when spec.Output = KMeansOutput.Assignments ->
                    if needed.Contains ClusterColumn then
                        reading (needed.Remove ClusterColumn)
                    else
                        Some needed, kept
                | KMeans _
                | Bootstrap _ -> keep (Some(reads step))
                | Derive(name, _) -> reading (needed.Remove name)
                | Window spec -> reading (needed.Remove spec.As)
                | Project pairs ->
                    match pairs |> List.filter (fun (_, out) -> needed.Contains out) with
                    | [] -> keep (Some(reads step))
                    | used -> Some(reads (Project used)), Project used :: kept
                | GroupBy(keys, aggs) ->
                    match aggs |> List.filter (fun a -> needed.Contains a.Name) with
                    | [] -> keep (Some(reads step))
                    | used -> Some(reads (GroupBy(keys, used))), GroupBy(keys, used) :: kept
                | Join(Ref table, _, _) when List.contains table joined -> reading needed
                | Filter _
                | Sort _
                | Limit _
                | Define _ -> reading needed
                | Join _
                | Distinct
                | Pivot _
                | Unpivot _
                | Fit _
                | Predict _
                | Union _
                | Intersect _
                | Except _ -> keep None

        expandedSteps pipeline
        |> Result.map (fun steps -> List.foldBack (snd >> cutStep) steps (Some(Set.ofList columns), []) |> snd)

    // ── The leading roll-up ───────────────────────────────────────

    /// The subject depth a pipeline over a fact table's slice rolls the table
    /// up to before anything else reads it, which a store's grouped read may
    /// answer in its place; or why it has none. Pure.
    ///
    /// The leading roll-up is the pipeline's first steps, its functions
    /// expanded: any filters, each reading only columns the roll-up groups
    /// by, then one `groupBy` whose keys are the first `depth` of the table's
    /// subject `levels` (in any order), the period's start and end and, at a
    /// grain coarser than the table's own periods, its label; and whose every
    /// aggregate is a `sum` of one of the read's `metrics`. Each such filter
    /// keeps or drops whole groups, so the remainder of the pipeline sees the
    /// groups it would have seen. A `define` changes no frame and is passed
    /// over.
    let internal leadingRollUp
        (levels: string list)
        (metrics: string list)
        (grain: string)
        (pipeline: Transform list)
        : Result<int, string> =
        let quotedList (names: string list) =
            names |> List.map (sprintf "'%s'") |> String.concat ", "

        let periodKeys =
            [ FactBrowseSlice.FromColumn; FactBrowseSlice.ToColumn ]
            @ (if grain = FactPeriodGrain.Native then
                   []
               else
                   [ FactBrowseSlice.LabelColumn ])

        let rollUp (filters: ColExpr list) (keys: string list) (aggs: Agg list) =
            let depth = levels |> List.takeWhile (fun l -> List.contains l keys) |> List.length

            let grouped = Set.ofList (List.truncate depth levels @ periodKeys)

            match
                keys |> List.filter (fun k -> not (grouped.Contains k)),
                [ FactBrowseSlice.FromColumn; FactBrowseSlice.ToColumn ]
                |> List.filter (fun k -> not (List.contains k keys))
            with
            | extra :: _, _ ->
                Error(
                    sprintf
                        "its groupBy keeps the column '%s', and a store's grouped read keeps only the leading subject levels (%s) and the period"
                        extra
                        (quotedList levels)
                )
            | [], missing :: _ ->
                Error(sprintf "its groupBy does not keep the column '%s', so it sums across periods" missing)
            | [], [] ->
                match aggs |> List.tryFind (fun a -> a.Fn <> Sum || not (List.contains a.Of metrics)) with
                | Some agg ->
                    Error(
                        sprintf
                            "its aggregate '%s' is not a sum of a metric the view reads (%s), which is all a store's grouped read answers"
                            agg.Name
                            (quotedList metrics)
                    )
                | None ->
                    match
                        filters
                        |> List.collect exprColumns
                        |> List.tryFind (fun c -> not (List.contains c keys))
                    with
                    | Some column ->
                        Error(
                            sprintf
                                "a filter before its groupBy reads the column '%s', which the groupBy does not keep"
                                column
                        )
                    | None -> Ok depth

        let rec lead (filters: ColExpr list) (steps: Transform list) =
            match steps with
            | Define _ :: rest -> lead filters rest
            | Filter e :: rest -> lead (e :: filters) rest
            | GroupBy(keys, aggs) :: _ -> rollUp filters keys aggs
            | step :: _ ->
                Error(sprintf "its first step after any filter is a %s, not a groupBy" (PipelineProfile.stepName step))
            | [] -> Error "it has no groupBy"

        match FnDef.expand pipeline with
        | Error e -> Error(sprintf "its functions could not be expanded (%s)" (DataFrame.errorString e))
        | Ok expanded -> lead [] expanded

    // ── The slice's withheld cells ────────────────────────────────

    let internal cellsOf (name: string) (table: Table) : Cell list =
        table
        |> Table.tryColumn name
        |> Option.map Column.toCells
        |> Option.defaultValue []

    /// Each metric's withheld cells in the slice, by policy, in policy order.
    /// A metric with none is absent.
    let private withheldByMetric (slice: FactSlice) (table: Table) : Map<string, PipelineWithheldCount list> =
        slice.Metrics
        |> List.choose (fun m ->
            let policies =
                cellsOf (FactBrowseSlice.metricColumn m.Metric "withheld") table
                |> List.choose CellRead.text

            match policies with
            | [] -> None
            | policies ->
                Some(
                    m.Metric,
                    policies
                    |> List.countBy id
                    |> List.sortBy fst
                    |> List.map (fun (policy, count) -> ({ PolicyRef = policy; Count = count }: PipelineWithheldCount))
                ))
        |> Map.ofList

    /// The slice columns through which a metric's withheld cells are read: its
    /// value and its rendering.
    let private withheldSources (metric: string) : Set<string> =
        set [
            FactBrowseSlice.metricColumn metric ""
            FactBrowseSlice.metricColumn metric "rendering"
        ]

    /// True when a lineage reads any of metric `m`'s columns.
    let internal readsMetric (metric: string) (read: Set<string>) : bool =
        read
        |> Set.exists (fun c -> c = metric || c.StartsWith(metric + "/", StringComparison.Ordinal))

    let private mergeCounts (counts: PipelineWithheldCount list) : PipelineWithheldCount list =
        counts
        |> List.groupBy _.PolicyRef
        |> List.sortBy fst
        |> List.map (fun (policy, group) -> {
            PipelineWithheldCount.PolicyRef = policy
            Count = group |> List.sumBy _.Count
        })

    // ── Evaluation ────────────────────────────────────────────────

    let private nulled (field: Field) (column: Column) : Result<Column, PipelineRefusal> =
        Column.ofCells column.Name field.Type (List.replicate (Column.length column) Null)
        |> Result.mapError (fun e -> PipelineRefusal.EvaluationFailed(ColumnCodec.errorString e))

    /// A slice the evaluation read: the request's table, or a joined one.
    /// `Column` names a slice column as a lineage reads it, and `Label` a
    /// metric as the withheld report names it.
    type private SliceRead = {
        Slice: FactSlice
        Table: Table
        Column: string -> string
        Label: string -> string
    }

    /// The admitted fact ids of the metrics a lineage reads, in slice order.
    let private factIdsRead (source: SliceRead) (read: Set<string>) : string list =
        let slice, table = source.Slice, source.Table

        slice.Metrics
        |> List.filter (fun m -> readsMetric (source.Column m.Metric) read)
        |> List.collect (fun m ->
            List.zip
                (cellsOf (FactBrowseSlice.metricColumn m.Metric "fact_id") table)
                (cellsOf (FactBrowseSlice.metricColumn m.Metric "withheld") table)
            |> List.choose CellRead.textWhereNull)
        |> List.distinct

    /// Each slice held for evaluation, or the first refusal.
    let private holdAll
        (slices: (string * FactSlice) list)
        : Result<(string * FactSlice * Table) list, PipelineRefusal> =
        let rec go acc rest =
            match rest with
            | [] -> Ok(List.rev acc)
            | (table, slice) :: rest ->
                match FactBrowseSlice.hold slice with
                | Error reason -> Error(PipelineRefusal.SliceRefused reason)
                | Ok held -> go ((table, slice, DataFrame.toTable held.Prepared) :: acc) rest

        go [] slices

    // ── What a seeded step costs ──────────────────────────────────

    /// The most values the clusterings of one pipeline may read: for each, its
    /// rows by features by clusters by restarts by passes, and, where its
    /// summary states a silhouette, every pair of a group's rows by features.
    let MaxClusteringReads: int64 = 1_000_000_000L

    /// The most values the resamplings of one pipeline may read and write: for
    /// each, its rows by replicates by aggregates, and, where it answers the
    /// replicates, the cells of that table.
    let MaxResamplingReads: int64 = 5_000_000L

    /// What one seeded step reads at most over its input.
    type private SeededCost = {
        Verb: string
        Reads: bigint
        Bound: int64
        /// What to ask less of.
        Fewer: string
    }

    /// The rows of each group of `table` by `keys`; one group, possibly empty,
    /// where there are no keys.
    let private groupSizes (keys: string list) (table: Table) : int list =
        match keys with
        | [] -> [ Table.rowCount table ]
        | keys ->
            keys
            |> List.map (fun k -> cellsOf k table)
            |> List.transpose
            |> List.countBy id
            |> List.map snd

    /// What a seeded step reads at most over the table it is given, or `None`
    /// for a step that draws nothing. A count the evaluator refuses (below
    /// one) counts as one, and so does an empty input.
    let private seededCost (step: Transform) : (Table -> SeededCost) option =
        let atLeastOne (n: int) = bigint (max 1 n)

        let literal (slot: Slot<int>) =
            Slot.tryLit slot |> Option.defaultValue 1 |> atLeastOne

        let rowsOf (table: Table) = atLeastOne (Table.rowCount table)

        match step with
        | KMeans spec ->
            Some(fun table ->
                let features = atLeastOne spec.Features.Length

                let pairs =
                    if spec.Silhouette && spec.Output = KMeansOutput.Summary then
                        groupSizes spec.GroupBy table
                        |> List.sumBy (fun n -> bigint n * bigint n * features)
                    else
                        0I

                {
                    Verb = PipelineProfile.stepName step
                    Reads =
                        rowsOf table
                        * features
                        * literal spec.K
                        * atLeastOne spec.Restarts
                        * atLeastOne spec.MaxIterations
                        + pairs
                    Bound = MaxClusteringReads
                    Fewer = "clusters, restarts or passes"
                })
        | Bootstrap spec ->
            Some(fun table ->
                let replicates = literal spec.Replicates
                let aggregates = atLeastOne spec.Aggregates.Length

                let written =
                    match spec.Output with
                    | BootstrapOutput.Summary -> 0I
                    | BootstrapOutput.Replicates ->
                        bigint (groupSizes spec.GroupBy table).Length
                        * replicates
                        * (bigint spec.GroupBy.Length + 1I + aggregates)

                {
                    Verb = PipelineProfile.stepName step
                    Reads = rowsOf table * replicates * aggregates + written
                    Bound = MaxResamplingReads
                    Fewer = "replicates"
                })
        | Filter _
        | Project _
        | Derive _
        | GroupBy _
        | Join _
        | Window _
        | Pivot _
        | Unpivot _
        | Sort _
        | Distinct
        | Limit _
        | Union _
        | Intersect _
        | Except _
        | Define _
        | Fit _
        | Predict _ -> None

    /// Refuse, by its position and the bound, the first seeded step that takes
    /// what the pipeline's steps of its verb read over that verb's bound. Each
    /// is measured over the rows it is given, so the steps before it are
    /// evaluated first, every seeded one among them already within its bound;
    /// a pipeline with no seeded step evaluates nothing here.
    let private withinSeededBounds
        (resolve: string -> Result<Table, EvalError>)
        (pipeline: Transform list)
        (prepared: Prepared)
        : Result<unit, PipelineRefusal> =
        let rec go
            (spent: Map<string, bigint>)
            (input: Prepared)
            (pending: Transform list)
            (steps: (int * Transform) list)
            =
            match steps with
            | [] -> Ok()
            | (position, step) :: rest ->
                match seededCost step with
                | None -> go spent input (step :: pending) rest
                | Some costOver ->
                    match DataFrame.evalToPrepared resolve Map.empty (List.rev pending) input with
                    | Error e -> Error(PipelineRefusal.EvaluationFailed(DataFrame.errorString e))
                    | Ok given ->
                        let cost = costOver (DataFrame.toTable given)
                        let reads = cost.Reads + (spent.TryFind cost.Verb |> Option.defaultValue 0I)

                        if reads > bigint cost.Bound then
                            Error(
                                PipelineRefusal.EvaluationFailed(
                                    sprintf
                                        "step %d takes the values the pipeline's %s steps read to %s, over the bound of %d; narrow the slice or ask for fewer %s, since a longer computation belongs to a job"
                                        position
                                        cost.Verb
                                        (string reads)
                                        cost.Bound
                                        cost.Fewer
                                )
                            )
                        else
                            go (spent.Add(cost.Verb, reads)) given [ step ] rest

        expandedSteps pipeline |> Result.bind (go Map.empty prepared [])

    /// Evaluate a decoded pipeline over a gated slice and the gated slices of
    /// the fact tables it joins (`joined`, by table id): the static walk, the
    /// seeded steps' bounds, the evaluation, the withheld rule over every
    /// slice, the cap and the record. Pure: the slices are the only input.
    /// `request` is the request as the caller made it; `readAt` is when the
    /// slices were read.
    let evaluateJoined
        (request: PipelineToolRequest)
        (pipeline: Transform list)
        (slice: FactSlice)
        (joined: (string * FactSlice) list)
        (readAt: DateTime)
        : Result<PipelineToolResult, PipelineRefusal> =
        match FactBrowseSlice.hold slice, holdAll joined with
        | Error reason, _ -> Error(PipelineRefusal.SliceRefused reason)
        | _, Error refusal -> Error refusal
        | Ok held, Ok heldJoined ->
            let source = DataFrame.toTable held.Prepared

            let tables = heldJoined |> List.map (fun (table, _, t) -> table, t) |> Map.ofList

            let reads = [
                {
                    Slice = slice
                    Table = source
                    Column = id
                    Label = id
                }
                for (table, joinedSlice, t) in heldJoined do
                    {
                        Slice = joinedSlice
                        Table = t
                        Column = joinedColumn table
                        Label = fun metric -> table + ":" + metric
                    }
            ]

            // A prediction's model is fitted over the request's own table,
            // as the slice was read; a join's table is its own slice.
            let resolve (name: string) =
                match tables.TryFind name with
                | Some t -> Ok t
                | None when name = request.TableId -> Ok source
                | None -> Error(UnresolvedSource name)

            match lineageJoined request.TableId source.Schema (tables |> Map.map (fun _ t -> t.Schema)) pipeline with
            | Error refusal -> Error refusal
            | Ok lineage ->
                match
                    withinSeededBounds resolve pipeline held.Prepared
                    |> Result.bind (fun () ->
                        DataFrame.evalPrepared resolve Map.empty pipeline held.Prepared
                        |> Result.mapError (DataFrame.errorString >> PipelineRefusal.EvaluationFailed))
                with
                | Error refusal -> Error refusal
                | Ok result ->
                    let rows = Table.rowCount result
                    let cells = rows * List.length result.Columns

                    match SpecTool.withinCap cells with
                    | Error refusal -> Error(PipelineRefusal.ofDoor refusal)
                    | Ok() ->
                        // Every withheld metric of every slice: its label, the
                        // lineage columns it is read through, its counts.
                        let withheld =
                            reads
                            |> List.collect (fun r ->
                                withheldByMetric r.Slice r.Table
                                |> Map.toList
                                |> List.map (fun (m, counts) ->
                                    r.Label m, Set.map r.Column (withheldSources m), counts))

                        let all =
                            reads
                            |> List.collect (fun r -> r.Table.Schema |> List.map (fun f -> r.Column f.Name))
                            |> Set.ofList

                        let lineageOf (column: string) =
                            lineage.TryFind column |> Option.defaultValue all

                        let withheldColumns =
                            result.Schema
                            |> List.choose (fun field ->
                                let read = lineageOf field.Name

                                match
                                    withheld
                                    |> List.filter (fun (_, sources, _) ->
                                        not (Set.isEmpty (Set.intersect read sources)))
                                with
                                | [] -> None
                                | metrics ->
                                    Some {
                                        Column = field.Name
                                        Metrics = metrics |> List.map (fun (label, _, _) -> label)
                                        Withheld =
                                            metrics |> List.collect (fun (_, _, counts) -> counts) |> mergeCounts
                                    })

                        let withheldNames = withheldColumns |> List.map _.Column |> Set.ofList

                        let columns =
                            List.zip result.Schema result.Columns
                            |> List.map (fun (field, column) ->
                                if withheldNames.Contains field.Name then
                                    nulled field column
                                else
                                    Ok column)

                        match
                            columns
                            |> List.tryPick (function
                                | Error e -> Some e
                                | Ok _ -> None)
                        with
                        | Some refusal -> Error refusal
                        | None ->
                            let table = {
                                result with
                                    Columns = columns |> List.choose Result.toOption
                            }

                            match FactBrowseSlice.encode table with
                            | Error reason -> Error(PipelineRefusal.EvaluationFailed reason)
                            | Ok encoded ->
                                let read = result.Schema |> List.map (fun f -> lineageOf f.Name) |> Set.unionMany

                                let ids = reads |> List.collect (fun r -> factIdsRead r read) |> List.distinct

                                Ok {
                                    Request = {
                                        request with
                                            Pipeline = DataFrameCodec.encodePipeline pipeline
                                    }
                                    Table = encoded
                                    Rows = rows
                                    Columns = result.Schema |> List.map _.Name
                                    Withheld = withheldColumns
                                    PipelineHash = IncrementalCodec.pipelineHash pipeline
                                    RunStamp = slice.RunStamp
                                    ReadAt = readAt
                                    SliceCells = reads |> List.sumBy _.Slice.CellCount
                                    FactIds = List.truncate PopulationQuery.MaxTopK ids
                                    FactIdCount = List.length ids
                                }

    /// Evaluate a decoded pipeline over a gated slice, its only source: the
    /// static walk, the evaluation, the withheld rule, the bound and the
    /// record. Pure. `request` is the request as the caller made it; `readAt`
    /// is when the slice was read.
    let evaluate
        (request: PipelineToolRequest)
        (pipeline: Transform list)
        (slice: FactSlice)
        (readAt: DateTime)
        : Result<PipelineToolResult, PipelineRefusal> =
        evaluateJoined request pipeline slice [] readAt

    // ── The answer ────────────────────────────────────────────────

    let private periodText (from: DateTime) (until: DateTime) : string =
        let text (t: DateTime) =
            if t.TimeOfDay = TimeSpan.Zero then
                t.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
            else
                t.ToString("o", CultureInfo.InvariantCulture)

        text from + ".." + text until

    /// The text the model reads for an evaluated pipeline: the shape, the
    /// column names and the withheld report — never a cell value.
    let summary (result: PipelineToolResult) : string =
        let withheld =
            match result.Withheld with
            | [] -> "Nothing is withheld."
            | columns ->
                columns
                |> List.map (fun c ->
                    sprintf
                        "'%s' (%s; it reads %s)"
                        c.Column
                        (PipelineRefusal.withheldPhrase c.Withheld)
                        (String.concat ", " c.Metrics))
                |> String.concat ", "
                |> sprintf "Withheld, with their cells empty: %s."

        sprintf
            "Evaluated the pipeline over fact table '%s' for %s%s (%d cell(s) read): the result has %d row(s) and %d column(s): %s. %s The user sees the result; it carries none of its values here, so state none and retype no figure."
            result.Request.TableId
            (periodText result.Request.PeriodFrom result.Request.PeriodTo)
            (match result.Request.PathPrefix with
             | [] -> ""
             | prefix -> sprintf " under %s" (String.concat ">" prefix))
            result.SliceCells
            result.Rows
            (List.length result.Columns)
            (result.Columns |> List.map (sprintf "'%s'") |> String.concat ", ")
            withheld

    /// The text a refusal answers with.
    let refusalText (refusal: PipelineRefusal) : string = SpecTool.refusalText Name [ refusal ]

    /// The steps checked before anything is read: against the deployment's
    /// profile when it registered one (answering the joins its relation check
    /// admitted), and for another source, a parameter or the clock. With no
    /// profile a seeded step is refused by name: it runs only under a profile
    /// that admits it.
    let private admitted
        (profile: RegisteredPipelineProfile option)
        (caller: PipelineCaller)
        (table: string)
        (pipeline: Transform list)
        : Result<PipelineJoin list, PipelineRefusal> =
        match profile with
        | None ->
            match PipelineProfile.notOffered PipelineProfile.knownSteps pipeline with
            | Some refusal -> Error refusal
            | None -> preflight false false pipeline |> Result.map (fun () -> [])
        | Some registered ->
            PipelineProfile.admit registered caller table pipeline
            |> Result.bind (fun joins ->
                preflight (not joins.IsEmpty) registered.Profile.Models pipeline
                |> Result.map (fun () -> joins))

    // ── Over the spec-tool door ───────────────────────────────────

    /// `evaluate_pipeline`'s spec: the decoded pipeline, the assertion its
    /// arguments ask for, and the joins the profile's relation check admitted
    /// (filled by validation).
    type Spec = {
        /// The pipeline, decoded step by step.
        Pipeline: Transform list
        /// The `assert` argument, when the arguments carry one.
        Assert: PipelineAssertionRequest option
        /// The joins the deployment's profile admitted.
        Joins: PipelineJoin list
    }

    /// The request the arguments name, the pipeline decoded. `asserting`:
    /// whether the deployment composes derived assertions; where it does not,
    /// arguments carrying `assert` are refused before anything else.
    let internal decodeRoot (asserting: bool) (root: JsonElement) : Result<SpecRequest<Spec>, PipelineRefusal> =
        match assertionOfRoot root with
        | Ok(Some _)
        | Error _ when not asserting -> Error PipelineRefusal.AssertionNotOffered
        | Error refusal -> Error refusal
        | Ok assertion ->
            requestOfRoot root
            |> Result.bind (fun request ->
                decode request.Pipeline
                |> Result.map (fun pipeline -> {
                    Slice = {
                        TableId = request.TableId
                        PeriodFrom = request.PeriodFrom
                        PeriodTo = request.PeriodTo
                        SubjectPrefix = request.PathPrefix
                        Metrics = request.Metrics
                    }
                    Spec = {
                        Pipeline = pipeline
                        Assert = assertion
                        Joins = []
                    }
                }))

    /// The request record a decoded request is evaluated as.
    let internal requestRecord (request: SpecRequest<Spec>) : PipelineToolRequest = {
        TableId = request.Slice.TableId
        PeriodFrom = request.Slice.PeriodFrom
        PeriodTo = request.Slice.PeriodTo
        PathPrefix = request.Slice.SubjectPrefix
        Metrics = request.Slice.Metrics
        Pipeline = DataFrameCodec.encodePipeline request.Spec.Pipeline
    }

    /// The evaluation over the door's gated read: the joined tables read over
    /// the request's period range and subject prefix, every metric of each,
    /// through the same gated read, then the pure evaluation. A joined table
    /// withheld whole is read, not refused: its columns are withheld through
    /// the join's lineage.
    let internal evaluateRead
        (read: SpecRead)
        (request: SpecRequest<Spec>)
        : Async<Result<PipelineToolResult, PipelineRefusal>> =
        async {
            let rec readJoined (acc: (string * FactSlice) list) (tables: string list) = async {
                match tables with
                | [] -> return Ok(List.rev acc)
                | table :: rest ->
                    match! read.Read table [] with
                    | Error refusal -> return Error(PipelineRefusal.ofDoor refusal)
                    | Ok slice when slice.CellCount = 0 -> return Error(PipelineRefusal.NoFacts table)
                    | Ok slice -> return! readJoined ((table, slice) :: acc) rest
            }

            match! readJoined [] (request.Spec.Joins |> List.map _.Joined |> List.distinct) with
            | Error refusal -> return Error refusal
            | Ok joined ->
                return evaluateJoined (requestRecord request) request.Spec.Pipeline read.Slice joined read.ReadAt
        }

    /// The steps checked before anything is read, as the door's validation.
    let internal validateUnder
        (profile: RegisteredPipelineProfile option)
        (scope: ResolvedScope)
        (principal: string)
        (request: SpecRequest<Spec>)
        : Result<Spec, PipelineRefusal list> =
        admitted profile { Scope = scope; Principal = principal } request.Slice.TableId request.Spec.Pipeline
        |> Result.map (fun joins -> { request.Spec with Joins = joins })
        |> Result.mapError List.singleton

    /// What the door reads of an evaluation: its table, shape and withheld
    /// report, and no row declared as a fact.
    let private projected (result: PipelineToolResult) : SpecResult = {
        Table = result.Table
        Rows = result.Rows
        Columns = result.Columns
        Withheld = result.Withheld
        Facts = []
    }

    /// `evaluate_pipeline` over the spec-tool door, under the deployment's
    /// pipeline profile (`None`: the full algebra, no join). Arguments carrying
    /// `assert` are refused: asserting is offered only where a deployment
    /// composes it (`PipelineAssertion`).
    let specToolUnder
        (profile: RegisteredPipelineProfile option)
        : SpecTool<Spec, PipelineRefusal, PipelineToolResult> =
        {
            Definition = definition
            OperationId = OperationId
            Version = ComputeVersion
            Decode = decodeRoot false
            Validate = validateUnder profile
            Evaluate = evaluateRead
            Hash = fun spec -> IncrementalCodec.pipelineHash spec.Pipeline
            Project = projected
            Summary = summary
            OfDoor = PipelineRefusal.ofDoor
        }

    /// The evaluation with the gated slice it was computed over, under no
    /// profile; the `assert` argument is decoded and not acted on.
    let internal evaluateSliced
        (deps: FactBrowseHandler.FactBrowseDeps)
        (scope: ResolvedScope)
        (principal: string)
        (argsJson: string)
        : Async<Result<FactSlice * PipelineToolResult, PipelineRefusal>> =
        async {
            let tool = {
                specToolUnder None with
                    Decode = decodeRoot true
            }

            match! SpecTool.evaluateSliced tool deps scope principal argsJson with
            | Ok(slice, _, result) -> return Ok(slice, result)
            | Error refusals -> return Error(List.head refusals)
        }

    /// The executor over explicit dependencies, under the deployment's
    /// pipeline profile (`None`: the full algebra, as a deployment that
    /// registered none has it). `deps` are the fact browse's; the slice is
    /// read under `scope` for `principal`, with the gate asked at
    /// `FactToolResult`. Arguments carrying `assert` are refused: asserting is
    /// offered only where a deployment composes it (`PipelineAssertion`).
    let answerUnder
        (profile: RegisteredPipelineProfile option)
        (deps: FactBrowseHandler.FactBrowseDeps)
        (scope: ResolvedScope)
        (principal: string)
        (argsJson: string)
        : Async<Result<PipelineToolResult, PipelineRefusal>> =
        async {
            match! SpecTool.answer (specToolUnder profile) deps scope principal argsJson with
            | Ok(result, _) -> return Ok result
            | Error refusals -> return Error(List.head refusals)
        }

    /// `answerUnder` with no profile: the full algebra and no join.
    let answerWith
        (deps: FactBrowseHandler.FactBrowseDeps)
        (scope: ResolvedScope)
        (principal: string)
        (argsJson: string)
        : Async<Result<PipelineToolResult, PipelineRefusal>> =
        answerUnder None deps scope principal argsJson