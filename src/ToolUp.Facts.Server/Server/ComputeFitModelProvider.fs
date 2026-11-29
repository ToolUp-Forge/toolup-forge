// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

namespace ToolUp.Facts

open System
open System.Globalization
open System.Reflection
open System.Security.Cryptography
open System.Text
open Fuaran.Core
open Fuaran.Compute
open ToolUp.Platform
open ToolUp.Platform.Infra

// ─── A Compute `Fit` as a governed model artifact ───────────────────────
//
// The model registry, the scorer and the evaluation harness are provider
// neutral, and every provider before this one ran outside the gate's reach.
// This provider runs in process on `Fuaran.Compute`'s pinned kernel: it fits
// a pipeline whose last step is a `Fit`, keeps the coefficient table and the
// fit summary as the artifact, and scores with `Predict` over the stored
// coefficients. Its outcome is an ordinary `FitOutcome`, so the artifact is
// registered, approved, scored and evaluated by the shipped machinery,
// unchanged.
//
// **The composite key.** `SpecHash` is the pipeline's content address
// (`Pipeline.hash`: `sha256:` and 64 lowercase hex over the canonical bytes,
// the same bytes on every host), carried in that prefixed form and minted
// under `Pipeline.hashAlgorithm`. `Seed` is `NoSeed`: the fit is
// deterministic, so a seed would split one model into many keys, and any
// other seed is refused. `ProviderVersion` is the loaded Compute release,
// read from its assembly, so a Compute pin raise re-keys every fit.
//
// **Only exactly classified pipelines.** A column whose bytes are not the
// same on every host (a host function the pipeline does not define, or an
// input declared host-rounded) is refused by name: a model whose scores the
// gate cannot reproduce is not one this provider registers.
//
// **An unchanged refit is not refitted.** The artifact is stored under its
// composite key; a fit whose key is already stored returns the stored
// outcome, re-derived from the stored bytes after their digest is checked.
// The key names everything the bytes depend on (the pipeline, an immutable
// vintage, the kernel's release), so the stored bytes are the refit's bytes.

/// Why the Compute fit provider refused a fit, a score or an evaluation.
[<RequireQualifiedAccess>]
type ComputeFitRefusal =
    /// The request carries a seed other than `ComputeFitModelProvider.NoSeed`.
    | SeedNotNone of seed: int64
    /// The specification is not a pipeline this provider can read.
    | SpecUnreadable of reason: string
    /// The specification's declared hash is not its pipeline's content address.
    | SpecHashMismatch of declared: string * computed: string
    /// The pipeline is not one regressor pipeline ending in one `Fit`.
    | NotAFit of reason: string
    /// A column the fit reads is not exactly classified: its bytes depend on
    /// the host (a host function, or a host-rounded input).
    | NotExact of column: string
    /// A dataset column has a type the kernel does not carry.
    | ColumnUnsupported of column: string * dtype: string
    /// A dataset value does not fit its kernel column.
    | ValueOutOfRange of column: string
    /// The dataset vintage could not be read.
    | DatasetUnavailable of reason: string
    /// The kernel refused the pipeline.
    | EvaluationFailed of reason: string
    /// The design is rank deficient: these terms are aliased.
    | RankDeficient of terms: string list
    /// The fit did not converge.
    | NotConverged
    /// The stored artifact could not be read, or is not what its reference names.
    | ArtifactUnavailable of reason: string

module ComputeFitRefusal =
    /// One line naming the refusal.
    let describe (refusal: ComputeFitRefusal) : string =
        match refusal with
        | ComputeFitRefusal.SeedNotNone seed ->
            sprintf "the Compute fit is deterministic and takes no seed; the request carries seed %d" seed
        | ComputeFitRefusal.SpecUnreadable reason -> sprintf "the specification is not a readable pipeline: %s" reason
        | ComputeFitRefusal.SpecHashMismatch(declared, computed) ->
            sprintf "the specification declares hash '%s' and its pipeline hashes to '%s'" declared computed
        | ComputeFitRefusal.NotAFit reason -> sprintf "the pipeline is not a fit: %s" reason
        | ComputeFitRefusal.NotExact column ->
            sprintf
                "column '%s' is not exactly classified: it reads a host function or a host-rounded value, and only exact pipelines are fitted"
                column
        | ComputeFitRefusal.ColumnUnsupported(column, dtype) ->
            sprintf "column '%s' is of type %s, which the Compute kernel does not carry" column dtype
        | ComputeFitRefusal.ValueOutOfRange column ->
            sprintf "a value of column '%s' is out of the kernel's range" column
        | ComputeFitRefusal.DatasetUnavailable reason -> sprintf "the dataset vintage is unavailable: %s" reason
        | ComputeFitRefusal.EvaluationFailed reason -> sprintf "the Compute kernel refused the pipeline: %s" reason
        | ComputeFitRefusal.RankDeficient terms ->
            sprintf "the design is rank deficient; aliased terms: %s" (String.concat ", " terms)
        | ComputeFitRefusal.NotConverged -> "the fit did not converge"
        | ComputeFitRefusal.ArtifactUnavailable reason -> sprintf "the fitted artifact is unavailable: %s" reason

/// The refusal, raised where a seam's signature has no `Result` (`IModelFitProvider.Fit`):
/// the fit envelope reports it as the provider's failure, naming it.
exception ComputeFitRefused of ComputeFitRefusal with
    override this.Message = ComputeFitRefusal.describe this.Data0

[<RequireQualifiedAccess>]
[<CompilationRepresentation(CompilationRepresentationFlags.ModuleSuffix)>]
module ComputeFitModelProvider =

    /// The provider's kind: the composite key's `ProviderId`.
    [<Literal>]
    let Kind = "fuaran.compute.fit"

    /// The seed every Compute fit carries: none, spelled as zero, because the
    /// key's seed is an integer on the wire.
    [<Literal>]
    let NoSeed = 0L

    /// The column `Predict` appends: the scored value.
    [<Literal>]
    let PredictedColumn = "predicted"

    /// The format the stored artifact declares.
    [<Literal>]
    let ArtifactFormat = "fuaran.compute.fit/v1"

    /// The data type the artifact is stored under.
    [<Literal>]
    let ArtifactDataType = "toolup.model.compute-fit"

    /// The diagnostics an ungrouped fit reports, from its summary.
    let DeclaredGates = [ "n"; "df"; "rank"; "sigma"; "r2"; "deviance"; "iterations"; "converged" ]

    /// The metrics an evaluation reports.
    let DeclaredMetrics = [ "mae"; "mse"; "rmse"; "n" ]

    /// The loaded Compute release: the provider version every key carries.
    let ProviderVersion: string =
        let attribute =
            typeof<FitSpec>.Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()

        match attribute with
        | null -> typeof<FitSpec>.Assembly.GetName().Version.ToString(3)
        | a ->
            match a.InformationalVersion.IndexOf '+' with
            | -1 -> a.InformationalVersion
            | at -> a.InformationalVersion.Substring(0, at)

    let private sequence (results: Result<'a, 'e> list) : Result<'a list, 'e> =
        let folded =
            results
            |> List.fold
                (fun acc r ->
                    match acc, r with
                    | Error e, _ -> Error e
                    | Ok xs, Ok x -> Ok(x :: xs)
                    | Ok _, Error e -> Error e)
                (Ok [])

        Result.map List.rev folded

    // ---- the pipeline ----

    /// The regressor pipeline and the fit it ends in.
    let private split (pipeline: Transform list) : Result<Transform list * FitSpec, ComputeFitRefusal> =
        let models =
            pipeline
            |> List.filter (function
                | Fit _
                | Predict _ -> true
                | _ -> false)

        match List.rev pipeline, models with
        | Fit fit :: rest, [ _ ] ->
            if fit.Output <> FitOutput.Coefficients then
                Error(ComputeFitRefusal.NotAFit "the fit must answer its coefficients")
            else
                Ok(List.rev rest, fit)
        | _, [] -> Error(ComputeFitRefusal.NotAFit "it has no fit step")
        | Fit _ :: _, _ -> Error(ComputeFitRefusal.NotAFit "only its last step may fit or predict")
        | _ -> Error(ComputeFitRefusal.NotAFit "its last step is not a fit")

    /// The specification of a fit: the pipeline's canonical text, under its
    /// content address and the rule that minted it.
    let spec (pipeline: Transform list) : Result<ModelSpecRef, ComputeFitRefusal> =
        match split pipeline with
        | Error e -> Error e
        | Ok _ ->
            match Pipeline.canonicalText pipeline, Pipeline.hash pipeline with
            | Ok text, Ok hash ->
                Ok {
                    Payload = text
                    SpecHash = hash
                    SpecHashAlgorithm = Pipeline.hashAlgorithm
                }
            | Error e, _
            | _, Error e -> Error(ComputeFitRefusal.SpecUnreadable e)

    /// A fit request for `pipeline` over `vintage`, with no seed.
    let request
        (vintage: DatasetVersionRef)
        (pipeline: Transform list)
        (gates: GateSpec list)
        (submitter: SubmitterClass)
        : Result<FitRequest, ComputeFitRefusal> =
        spec pipeline
        |> Result.map (fun specRef -> {
            ScopeId = vintage.ScopeId
            DatasetVersion = vintage
            SpecRef = specRef
            ProviderKind = Kind
            Seed = NoSeed
            Gates = gates
            SubmitterClass = submitter
        })

    /// The pipeline a specification carries, checked against its declared hash.
    let private readSpec (declaredHash: string) (payload: string) =
        match DataFrameCodec.decodePipeline payload with
        | Error e -> Error(ComputeFitRefusal.SpecUnreadable(ColumnCodec.errorString e))
        | Ok pipeline ->
            match Pipeline.hash pipeline with
            | Error e -> Error(ComputeFitRefusal.SpecUnreadable e)
            | Ok hash when hash <> declaredHash -> Error(ComputeFitRefusal.SpecHashMismatch(declaredHash, hash))
            | Ok _ -> split pipeline |> Result.map (fun (prefix, fit) -> pipeline, prefix, fit)

    /// The first column the fit reads whose bytes are not the same on every
    /// host: a column of the regressor pipeline's output, or a term, the
    /// offset or the response of the fit.
    let private inexact (schema: Schema) (prefix: Transform list) (fit: FitSpec) : string option =
        let knowledge = SchemaWalk.ofPipeline schema prefix

        let marked =
            SchemaWalk.columns knowledge
            |> List.tryFind (fun c -> c.Exactness = Exactness.HostRounded)
            |> Option.map _.Name

        let probe = "__term"

        let reads (name, expr) =
            let walked = SchemaWalk.ofPipeline schema (prefix @ [ Derive(probe, expr) ])

            if SchemaWalk.exactnessOf probe walked = Some Exactness.HostRounded then
                Some name
            else
                None

        marked
        |> Option.orElse (
            ((fit.Response, Col fit.Response) :: fit.Predictors)
            @ (fit.Offset |> Option.map (fun o -> "offset", o) |> Option.toList)
            |> List.tryPick reads
        )

    // ---- the dataset as a kernel table ----

    let private timestampText (t: DateTimeOffset) : string =
        let utc = t.UtcDateTime
        let fraction = utc.ToString("fffffff", CultureInfo.InvariantCulture).TrimEnd '0'
        let whole = utc.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture)

        if fraction = "" then
            whole + "Z"
        else
            whole + "." + fraction + "Z"

    let private kernelType (column: DatasetColumn) : Result<ColumnType, ComputeFitRefusal> =
        match column.DType with
        | DatasetDType.Float -> Ok FloatType
        | DatasetDType.Int -> Ok IntType
        | DatasetDType.Bool -> Ok BoolType
        | DatasetDType.Text
        | DatasetDType.Categorical -> Ok StringType
        | DatasetDType.Decimal -> Ok DecimalType
        | DatasetDType.Timestamp -> Ok(TimestampType TimeUnit.Nanoseconds)

    let private kernelCell (column: DatasetColumn) (value: DatasetValue) : Result<Cell, ComputeFitRefusal> =
        let outOfRange = Error(ComputeFitRefusal.ValueOutOfRange column.Name)

        match value with
        | DatasetValue.Null -> Ok Null
        | DatasetValue.Float f when Double.IsFinite f -> Ok(Float f)
        | DatasetValue.Float _ -> outOfRange
        | DatasetValue.Int i when i >= int64 Int32.MinValue && i <= int64 Int32.MaxValue -> Ok(Int(int i))
        | DatasetValue.Int _ -> outOfRange
        | DatasetValue.Bool b -> Ok(Bool b)
        | DatasetValue.Text s
        | DatasetValue.Categorical s -> Ok(Str s)
        | DatasetValue.Decimal digits ->
            match Cell.decimal digits with
            | Some cell -> Ok cell
            | None -> outOfRange
        | DatasetValue.Timestamp t -> Ok(Cell.Timestamp(timestampText t))

    let private tableOf (columns: (string * ColumnType * Cell list) list) : Result<Table, ComputeFitRefusal> =
        columns
        |> List.map (fun (name, ty, cells) ->
            Column.ofCells name ty cells
            |> Result.map (fun c -> Field.create name ty, c)
            |> Result.mapError (fun e -> ComputeFitRefusal.EvaluationFailed(ColumnCodec.errorString e)))
        |> sequence
        |> Result.map (fun pairs -> {
            Schema = pairs |> List.map fst
            Columns = pairs |> List.map snd
        })

    /// A dataset frame as a kernel table, column for column.
    let private kernelTable (schema: DatasetSchema) (rows: DatasetRow list) : Result<Table, ComputeFitRefusal> =
        schema.Columns
        |> List.mapi (fun i column ->
            kernelType column
            |> Result.bind (fun ty ->
                rows
                |> List.map (fun row -> kernelCell column (List.item i row.Cells))
                |> sequence
                |> Result.map (fun cells -> column.Name, ty, cells)))
        |> sequence
        |> Result.bind tableOf

    let private eval (steps: Transform list) (table: Table) : Result<Table, ComputeFitRefusal> =
        DataFrame.evalPipeline steps table
        |> Result.mapError (DataFrame.errorString >> ComputeFitRefusal.EvaluationFailed)

    let private cells (column: string) (table: Table) : Cell list =
        Table.tryColumn column table
        |> Option.map Column.toCells
        |> Option.defaultValue []

    // ---- the artifact ----

    /// The artifact's bytes: the pipeline, the coefficients and the summary,
    /// in the canonical cross-host encoding.
    let private artifactBytes (pipelineText: string) (coefficients: Table) (summary: Table) =
        let encoded (table: Table) =
            ColumnCodec.tryEncode (Embedded table)
            |> Result.map (fun _ -> ColumnCodec.encodeJson (Embedded table))
            |> Result.mapError (fun e -> ComputeFitRefusal.EvaluationFailed(ColumnCodec.errorString e))

        match encoded coefficients, encoded summary with
        | Ok c, Ok s ->
            JObj [
                "format", JStr ArtifactFormat
                "pipeline", JStr pipelineText
                "coefficients", c
                "summary", s
            ]
            |> Canonical.tryWrite Rendering.CrossHost
            |> Result.map Encoding.UTF8.GetBytes
            |> Result.mapError ComputeFitRefusal.EvaluationFailed
        | Error e, _
        | _, Error e -> Error e

    let private sha256Hex (bytes: byte[]) =
        SHA256.HashData bytes |> Convert.ToHexStringLower

    /// The stored artifact read back: its pipeline, coefficients and summary.
    let private readArtifact (bytes: byte[]) =
        let unavailable reason =
            Error(ComputeFitRefusal.ArtifactUnavailable reason)

        let table (members: (string * JVal) list) (name: string) =
            match List.tryFind (fst >> (=) name) members with
            | None -> unavailable (sprintf "it holds no %s" name)
            | Some(_, value) ->
                match ColumnCodec.decodeJson value with
                | Ok(Embedded t) -> Ok t
                | Ok(Ref _) -> unavailable (sprintf "its %s are a reference" name)
                | Error e -> unavailable (ColumnCodec.errorString e)

        match Json.parse (Encoding.UTF8.GetString bytes) with
        | Error e -> unavailable e
        | Ok(JObj members) ->
            match List.tryFind (fst >> (=) "format") members, List.tryFind (fst >> (=) "pipeline") members with
            | Some(_, JStr ArtifactFormat), Some(_, JStr pipeline) ->
                table members "coefficients"
                |> Result.bind (fun c -> table members "summary" |> Result.map (fun s -> pipeline, c, s))
            | _ -> unavailable (sprintf "it is not a %s artifact" ArtifactFormat)
        | Ok _ -> unavailable "it is not an object"

    let private number (cell: Cell) : float option =
        match cell with
        | Float f -> Some f
        | Int i -> Some(float i)
        | Bool b -> Some(if b then 1.0 else 0.0)
        | Decimal digits ->
            match Double.TryParse(digits, NumberStyles.Float, CultureInfo.InvariantCulture) with
            | true, f -> Some f
            | _ -> None
        | _ -> None

    /// The summary's figures, where the fit is ungrouped, and the group count.
    let private diagnosticsOf (summary: Table) : Map<string, float> =
        let groups = Table.rowCount summary

        let figures =
            if groups = 1 then
                DeclaredGates
                |> List.choose (fun name ->
                    cells name summary
                    |> List.tryHead
                    |> Option.bind number
                    |> Option.map (fun v -> name, v))
            else
                []

        Map(("groups", float groups) :: figures)

    let private outcomeOf (key: FitCompositeKey) (objectId: string) (bytes: byte[]) (summary: Table) : FitOutcome = {
        CompositeKey = key
        ArtifactRef = {
            ArtifactId = objectId
            ContentHash = sha256Hex bytes
            ByteLength = int64 bytes.Length
        }
        Diagnostics = diagnosticsOf summary
        DiagnosticUnits = Map.empty
        GateVerdicts = []
        DurationMs = 0L
        CostUnits = 0.0
    }

    /// The object id the artifact of `key` is stored under.
    let artifactObjectId (key: FitCompositeKey) : string = "compute-fit-" + key.Hash

    /// The fitted coefficient and summary tables, checked as a declared
    /// forecast's fit is: an aliased term and a fit that did not converge are refused.
    let private fitTables (prefix: Transform list) (fit: FitSpec) (table: Table) =
        eval (prefix @ [ Fit fit ]) table
        |> Result.bind (fun coefficients ->
            let aliased =
                List.zip (cells "term" coefficients) (cells "estimate" coefficients)
                |> List.choose (function
                    | Str term, Null -> Some term
                    | _ -> None)

            if not (List.isEmpty aliased) then
                Error(ComputeFitRefusal.RankDeficient aliased)
            else
                eval (prefix @ [ Fit { fit with Output = FitOutput.Summary } ]) table
                |> Result.bind (fun summary ->
                    if cells "converged" summary |> List.contains (Bool false) then
                        Error ComputeFitRefusal.NotConverged
                    else
                        Ok(coefficients, summary)))

    /// Fit `request`: the stored artifact where its key is already stored,
    /// else a fit over the vintage, stored under its key.
    let fitWith
        (datasets: IDatasetStore)
        (artifacts: IDataObjectStore)
        (request: FitRequest)
        : Async<Result<FitOutcome, ComputeFitRefusal>> =
        async {
            if request.Seed <> NoSeed then
                return Error(ComputeFitRefusal.SeedNotNone request.Seed)
            else
                match readSpec request.SpecRef.SpecHash request.SpecRef.Payload with
                | Error e -> return Error e
                | Ok(_, prefix, fit) ->
                    let key =
                        FitCompositeKey.compute
                            request.SpecRef.SpecHash
                            (DatasetVersionRef.key request.DatasetVersion)
                            NoSeed
                            Kind
                            ProviderVersion

                    let objectId = artifactObjectId key

                    match! artifacts.Get(request.ScopeId, objectId) with
                    | Ok(_, bytes) ->
                        return
                            readArtifact bytes
                            |> Result.map (fun (_, _, summary) -> outcomeOf key objectId bytes summary)
                    | Error _ ->
                        let vintage = request.DatasetVersion

                        match! DatasetStore.readAll datasets vintage.ScopeId vintage.DatasetId vintage.Version with
                        | Error e -> return Error(ComputeFitRefusal.DatasetUnavailable(DatasetError.describe e))
                        | Ok(schema, rows) ->
                            let fitted =
                                kernelTable schema rows
                                |> Result.bind (fun table ->
                                    match inexact table.Schema prefix fit with
                                    | Some column -> Error(ComputeFitRefusal.NotExact column)
                                    | None -> fitTables prefix fit table)
                                |> Result.bind (fun (coefficients, summary) ->
                                    artifactBytes request.SpecRef.Payload coefficients summary
                                    |> Result.map (fun bytes -> bytes, summary))

                            match fitted with
                            | Error e -> return Error e
                            | Ok(bytes, summary) ->
                                match!
                                    artifacts.Save(
                                        request.ScopeId,
                                        objectId,
                                        bytes,
                                        ArtifactDataType,
                                        Kind,
                                        Map [ "compositeKey", key.Hash ],
                                        Versioned
                                    )
                                with
                                | Error e -> return Error(ComputeFitRefusal.ArtifactUnavailable(sprintf "%A" e))
                                | Ok _ -> return Ok(outcomeOf key objectId bytes summary)
        }

    // ---- scoring ----

    let private datasetType (input: DatasetSchema) (name: string) (ty: ColumnType) =
        let declared = input.Columns |> List.tryFind (fun c -> c.Name = name)

        match ty, declared with
        | FloatType, _ -> Ok DatasetDType.Float
        | IntType, _ -> Ok DatasetDType.Int
        | BoolType, _ -> Ok DatasetDType.Bool
        | DecimalType, _ -> Ok DatasetDType.Decimal
        | TimestampType _, _ -> Ok DatasetDType.Timestamp
        | StringType, Some c when c.DType = DatasetDType.Categorical -> Ok DatasetDType.Categorical
        | StringType, _ -> Ok DatasetDType.Text
        | other, _ -> Error(ComputeFitRefusal.ColumnUnsupported(name, ColumnType.tag other))

    let private datasetValue (cell: Cell) (dtype: DatasetDType) : DatasetValue =
        match cell, dtype with
        | Null, _ -> DatasetValue.Null
        | Float f, _ -> DatasetValue.Float f
        | Int i, DatasetDType.Float -> DatasetValue.Float(float i)
        | Int i, _ -> DatasetValue.Int(int64 i)
        | Bool b, _ -> DatasetValue.Bool b
        | Str s, DatasetDType.Categorical -> DatasetValue.Categorical s
        | Str s, _ -> DatasetValue.Text s
        | Decimal digits, _ -> DatasetValue.Decimal digits
        | Cell.Timestamp text, _ ->
            DatasetValue.Timestamp(
                DateTimeOffset.Parse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal)
            )
        | Date text, _ -> DatasetValue.Text text

    /// The kernel's result as a scored frame: the input's columns keep their
    /// declarations, and a column the pipeline added is plain and nullable.
    let private scored (input: DatasetSchema) (result: Table) : Result<ScorePrediction, ComputeFitRefusal> =
        result.Schema
        |> List.map (fun field ->
            datasetType input field.Name field.Type
            |> Result.map (fun dtype ->
                match input.Columns |> List.tryFind (fun c -> c.Name = field.Name) with
                | Some c when c.DType = dtype -> c
                | _ -> {
                    Name = field.Name
                    DType = dtype
                    Nullable = true
                    Role = DatasetColumnRole.Plain
                  }))
        |> sequence
        |> Result.map (fun columns ->
            let columnCells = columns |> List.map (fun c -> cells c.Name result |> Array.ofList)

            {
                Schema = { Columns = columns }
                Rows =
                    List.init (Table.rowCount result) (fun i -> {
                        Cells =
                            List.map2
                                (fun (c: DatasetColumn) (xs: Cell[]) -> datasetValue xs[i] c.DType)
                                columns
                                columnCells
                    })
            })

    /// Score `rows` with the stored coefficients of the artifact `context` names.
    let predictWith
        (artifacts: IDataObjectStore)
        (context: ScoreContext)
        (schema: DatasetSchema)
        (rows: DatasetRow list)
        : Async<Result<ScorePrediction, ComputeFitRefusal>> =
        async {
            match! artifacts.GetContent(context.ScopeId, context.Artifact.ContentHash) with
            | Error e -> return Error(ComputeFitRefusal.ArtifactUnavailable(sprintf "%A" e))
            | Ok bytes when sha256Hex bytes <> context.Artifact.ContentHash ->
                return
                    Error(ComputeFitRefusal.ArtifactUnavailable "its bytes do not hash to the artifact's content hash")
            | Ok bytes ->
                return
                    readArtifact bytes
                    |> Result.bind (fun (pipelineText, coefficients, _) ->
                        readSpec context.CompositeKey.SpecHash pipelineText
                        |> Result.map (fun (_, prefix, fit) -> prefix, fit, coefficients))
                    |> Result.bind (fun (prefix, fit, coefficients) ->
                        kernelTable schema rows
                        |> Result.bind (fun table ->
                            match inexact table.Schema prefix fit with
                            | Some column -> Error(ComputeFitRefusal.NotExact column)
                            | None ->
                                let predict =
                                    Predict {
                                        Fit = fit
                                        Model = PredictModel.Coefficients(Embedded coefficients)
                                        Scale = PredictScale.Response
                                        Interval = None
                                    }

                                eval (prefix @ [ predict ]) table))
                    |> Result.bind (scored schema)
        }

    // ---- evaluation ----

    /// The holdout's error, on the kernel: the mean absolute and squared
    /// error of `predicted` against the actuals' one target, read from the
    /// scored frame, which carries the target forward.
    let evaluateMetricsOf
        (predictionsSchema: DatasetSchema)
        (predictions: DatasetRow list)
        (actualsSchema: DatasetSchema)
        : Result<Map<string, float>, string> =
        match DatasetSchema.targets actualsSchema with
        | [ target ] ->
            let pick name =
                predictionsSchema.Columns
                |> List.tryFindIndex (fun c -> c.Name = name)
                |> Option.map (fun i -> List.item i predictionsSchema.Columns, i)

            match pick target.Name, pick PredictedColumn with
            | Some(yColumn, yi), Some(pColumn, pi) ->
                let frame = { Columns = [ yColumn; pColumn ] }

                let frameRows =
                    predictions
                    |> List.map (fun r -> {
                        Cells = [ List.item yi r.Cells; List.item pi r.Cells ]
                    })

                let error =
                    Binary(Sub, Cast(FloatType, Col yColumn.Name), Cast(FloatType, Col PredictedColumn))

                let steps = [
                    Derive("__error", error)
                    Derive("__absolute", ApplyFn(Abs, [ Col "__error" ]))
                    Derive("__squared", Binary(Mul, Col "__error", Col "__error"))
                    GroupBy(
                        [],
                        [
                            {
                                Name = "mae"
                                Fn = Mean
                                Of = "__absolute"
                            }
                            {
                                Name = "mse"
                                Fn = Mean
                                Of = "__squared"
                            }
                            {
                                Name = "n"
                                Fn = Count
                                Of = "__error"
                            }
                        ]
                    )
                    Derive("rmse", ApplyFn(Sqrt, [ Col "mse" ]))
                ]

                kernelTable frame frameRows
                |> Result.bind (eval steps)
                |> Result.mapError ComputeFitRefusal.describe
                |> Result.bind (fun result ->
                    DeclaredMetrics
                    |> List.map (fun name ->
                        match cells name result |> List.tryHead |> Option.bind number with
                        | Some v -> Ok(name, v)
                        | None -> Error(sprintf "the holdout states no %s" name))
                    |> sequence
                    |> Result.map Map.ofList)
            | None, _ -> Error(sprintf "the scored frame does not carry the target '%s'" target.Name)
            | _, None -> Error(sprintf "the scored frame has no '%s' column" PredictedColumn)
        | targets -> Error(sprintf "the holdout declares %d target columns; one is evaluated" (List.length targets))

/// The Compute fit provider: one object that fits, scores and evaluates
/// `ComputeFitModelProvider.Kind`. Register it as both the fit and the score
/// provider of a deployment. It holds the dataset store it fits from and the
/// data-object store its artifacts live in, and nothing between calls.
type ComputeFitModelProvider(datasets: IDatasetStore, artifacts: IDataObjectStore) =

    interface IModelFitProvider with
        member this.Capabilities = {
            ModelFitProviderCapabilities.none with
                Metrics = Some(this :> IModelEvaluationMetrics)
        }

        member _.Kind = ComputeFitModelProvider.Kind
        member _.ProviderVersion = ComputeFitModelProvider.ProviderVersion
        member _.DeclareGates() = ComputeFitModelProvider.DeclaredGates

        member _.Fit(request) = async {
            match! ComputeFitModelProvider.fitWith datasets artifacts request with
            | Ok outcome -> return outcome
            | Error refusal -> return raise (ComputeFitRefused refusal)
        }

    interface IModelScoreProvider with
        member _.Kind = ComputeFitModelProvider.Kind
        member _.ProviderVersion = ComputeFitModelProvider.ProviderVersion
        member _.RequiredInputColumns() = []

        member _.Predict(context, schema, rows) = async {
            match! ComputeFitModelProvider.predictWith artifacts context schema rows with
            | Ok prediction -> return Ok prediction
            | Error(ComputeFitRefusal.EvaluationFailed reason) -> return Error(ScoreError.InputSchemaMismatch reason)
            | Error refusal ->
                return
                    Error(ScoreError.ProviderFailed(ComputeFitModelProvider.Kind, ComputeFitRefusal.describe refusal))
        }

    interface IModelEvaluationMetrics with
        member _.EvaluateMetrics(predictionsSchema, predictions, actualsSchema, _actuals) = async {
            return ComputeFitModelProvider.evaluateMetricsOf predictionsSchema predictions actualsSchema
        }