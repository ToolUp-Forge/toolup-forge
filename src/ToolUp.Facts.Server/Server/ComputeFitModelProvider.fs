// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

namespace ToolUp.Facts

open System
open System.Globalization
open System.Numerics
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
// under `Pipeline.hashAlgorithm`. `Seed` is the seed the pipeline's one
// `bootstrap` step states, where the provider was given a model-pipeline
// profile that admits it, and `NoSeed` otherwise: the fit itself is
// deterministic, so any other seed would split one model into many keys, and
// is refused. `ProviderVersion` is the loaded Compute release,
// read from its assembly, joined to the artifact format, so a Compute pin
// raise re-keys every fit and so does a new artifact format: an artifact of
// one format never shares a key with an artifact of another.
//
// **The support.** The artifact records, for every dataset column its score
// reads, what the training vintage held of it: the least and greatest value
// of a number, the levels of a category, and no bound on a timestamp. A
// column with no non-missing training value is refused by name. An artifact
// in the earlier format records none and still loads and scores; it states
// that it declares no support (`FitSupport.Undeclared`).
//
// **Only exactly classified pipelines.** A column whose bytes are not the
// same on every host (a host function the pipeline does not define, or an
// input declared host-rounded) is refused by name: a model whose scores the
// gate cannot reproduce is not one this provider registers.
//
// **A refusal is final.** The fit and the score are deterministic, so a
// refusal of the request, of the vintage's content or by the kernel is the
// same refusal on every retry: it reaches the job layer as the provider's
// refusal and fails the job once. Only an unreadable vintage or artifact is
// reported as a failure a retry may clear.
//
// **An unchanged refit is not refitted.** The artifact is stored under its
// composite key; a fit whose key is already stored returns the stored
// outcome, re-derived from the stored bytes after their digest is checked.
// The key names everything the bytes depend on (the pipeline, an immutable
// vintage, the kernel's release), so the stored bytes are the refit's bytes.

/// Why the Compute fit provider refused a fit, a score or an evaluation.
[<RequireQualifiedAccess>]
type ComputeFitRefusal =
    /// The request or its specification states a seed the provider does not
    /// admit: a seed with no `bootstrap` step to draw from it, one its
    /// model-pipeline profile does not admit (every seed, where it has no
    /// profile), or one the other of the two does not state.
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
    /// An input the score reads has no non-missing value in the training
    /// vintage, so the fit could not declare its support.
    | NoTrainingValues of input: string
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
            sprintf
                "seed %d is not admitted: a fit takes a seed only from the one bootstrap step of its specification, stated by the request too, under a model-pipeline profile that admits it, and zero spells no seed"
                seed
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
            sprintf
                "a value of column '%s' is out of the kernel's range: the kernel holds finite floats and the decimals it reads, and an integer column the model reads holds 32-bit integers, so declare it as a decimal to carry larger ones"
                column
        | ComputeFitRefusal.DatasetUnavailable reason -> sprintf "the dataset vintage is unavailable: %s" reason
        | ComputeFitRefusal.NoTrainingValues input ->
            sprintf
                "input '%s' has no non-missing value in the training vintage, so the fit could not declare its support"
                input
        | ComputeFitRefusal.EvaluationFailed reason -> sprintf "the Compute kernel refused the pipeline: %s" reason
        | ComputeFitRefusal.RankDeficient terms ->
            sprintf "the design is rank deficient; aliased terms: %s" (String.concat ", " terms)
        | ComputeFitRefusal.NotConverged -> "the fit did not converge"
        | ComputeFitRefusal.ArtifactUnavailable reason -> sprintf "the fitted artifact is unavailable: %s" reason

    /// `true` when the same request may succeed later: the dataset vintage or
    /// the stored artifact could not be read. Every other refusal is a
    /// property of the request, the vintage's content or the kernel, which a
    /// retry does not move.
    let isRetriable (refusal: ComputeFitRefusal) : bool =
        match refusal with
        | ComputeFitRefusal.DatasetUnavailable _
        | ComputeFitRefusal.ArtifactUnavailable _ -> true
        | ComputeFitRefusal.SeedNotNone _
        | ComputeFitRefusal.SpecUnreadable _
        | ComputeFitRefusal.SpecHashMismatch _
        | ComputeFitRefusal.NotAFit _
        | ComputeFitRefusal.NotExact _
        | ComputeFitRefusal.ColumnUnsupported _
        | ComputeFitRefusal.ValueOutOfRange _
        | ComputeFitRefusal.NoTrainingValues _
        | ComputeFitRefusal.EvaluationFailed _
        | ComputeFitRefusal.RankDeficient _
        | ComputeFitRefusal.NotConverged -> false

/// The refusal, raised where a seam's signature has no `Result` (`IModelFitProvider.Fit`).
/// One a retry may clear is raised as is, and the fit envelope reports it as the
/// provider's failure; any other is raised as the cause of a
/// `ModelProviderRefusedException`, which the envelope reports as the provider's
/// refusal, failing the job once.
exception ComputeFitRefused of ComputeFitRefusal with
    override this.Message = ComputeFitRefusal.describe this.Data0

/// What a model pipeline may carry beyond its deterministic steps: one seeded
/// `bootstrap` step, and the seeds it may state. It is the provider's, kept
/// apart from the profile an assistant's pipelines are read against, so
/// admitting a resampling to one never admits it to the other. Built by
/// `ModelPipelineProfile.bootstrapUnder` and `bootstrapUnderAnySeed`.
[<Sealed>]
type ModelPipelineProfile internal (seeds: Set<int64> option) =
    /// The seeds a `bootstrap` step may state; `None` admits every one. Zero
    /// is never admitted: a composite key spells no seed with it.
    member _.Seeds = seeds

    member internal _.Admits(seed: int64) : bool =
        seed <> 0L && (seeds |> Option.forall (Set.contains seed))

/// Building a model-pipeline profile.
[<RequireQualifiedAccess>]
[<CompilationRepresentation(CompilationRepresentationFlags.ModuleSuffix)>]
module ModelPipelineProfile =

    /// A `bootstrap` step under one of `seeds`, and no other: a deployment
    /// that fixes its seeds in advance leaves no seed to choose by its result.
    let bootstrapUnder (seeds: int64 list) : ModelPipelineProfile =
        ModelPipelineProfile(Some(Set.ofList seeds))

    /// A `bootstrap` step under any seed but zero.
    let bootstrapUnderAnySeed: ModelPipelineProfile = ModelPipelineProfile None

/// What a fit's training vintage held of one input its score reads, stated
/// exactly as the vintage held it, never rounded.
[<RequireQualifiedAccess>]
type FitInputRange =
    /// A number (an int, float or decimal column): its least and its
    /// greatest non-missing training value.
    | Numeric of minimum: DatasetValue * maximum: DatasetValue
    /// A category (a categorical, text or boolean column): every level the
    /// training rows held, in ordinal order.
    | Levels of levels: string list
    /// A timestamp: a forecast reaches past the training periods by its
    /// nature, so the support states no bound on it.
    | Unbounded

/// One input's support: the input, by its column name, and its range.
type FitInputSupport = { Input: string; Range: FitInputRange }

/// The support an artifact declares: the range of every input its score
/// reads, over the training vintage its composite key names.
[<RequireQualifiedAccess>]
type FitSupport =
    /// Every input the score reads, in the order the pipeline reads them.
    | Declared of inputs: FitInputSupport list
    /// An artifact in an earlier format, named: it records nothing of the
    /// inputs it was trained on, so it declares no support. A refit records one.
    | Undeclared of format: string

/// Which way a value lies outside a declared support, stated without the
/// value and without the bound.
[<RequireQualifiedAccess>]
type FitSupportDirection =
    /// Below the least the training vintage held.
    | Below
    /// Above the greatest the training vintage held.
    | Above
    /// A level the training vintage never held.
    | UnseenLevel
    /// Not of the kind the training values were.
    | Incomparable

/// The first value a scored frame holds outside a declared support: input
/// by input in the support's order, then row by row.
[<RequireQualifiedAccess>]
type FitSupportBreach =
    /// The value is below the least the training vintage held.
    | BelowMinimum of input: string * value: string * minimum: string
    /// The value is above the greatest the training vintage held.
    | AboveMaximum of input: string * value: string * maximum: string
    /// The level is one the training vintage never held.
    | UnseenLevel of input: string * level: string
    /// The value is not of the kind the training values were (a number where
    /// levels were trained, or the reverse).
    | Incomparable of input: string * value: string
    /// A breach of an input the answering surface withholds: the input,
    /// which way it lies outside and the policies it is withheld under, and
    /// neither its value nor the bound, which are values of a series the
    /// surface may not disclose. Built by `FitSupport.redact`; the check
    /// (`FitSupport.breach`) never returns it.
    | Withheld of input: string * direction: FitSupportDirection * policies: string list

[<RequireQualifiedAccess>]
[<CompilationRepresentation(CompilationRepresentationFlags.ModuleSuffix)>]
module FitSupport =

    let private exactOf (value: DatasetValue) : (BigInteger * int) option =
        match value with
        | DatasetValue.Int i -> Some(BigInteger i, 0)
        | DatasetValue.Decimal digits ->
            let body = digits.TrimStart('-', '+')
            let point = body.IndexOf '.'

            let whole, fraction =
                if point < 0 then
                    body, ""
                else
                    body.Substring(0, point), body.Substring(point + 1)

            match BigInteger.TryParse("0" + whole + fraction, NumberStyles.None, CultureInfo.InvariantCulture) with
            | true, magnitude -> Some((if digits.StartsWith "-" then -magnitude else magnitude), fraction.Length)
            | _ -> None
        | _ -> None

    let private floatOf (value: DatasetValue) : float option =
        match value with
        | DatasetValue.Float f -> Some f
        | DatasetValue.Int i -> Some(float i)
        | DatasetValue.Decimal digits ->
            match Double.TryParse(digits, NumberStyles.Float, CultureInfo.InvariantCulture) with
            | true, f -> Some f
            | _ -> None
        | _ -> None

    /// The order of two numbers, `None` when either is not one. Exact over
    /// ints and decimals; where either side is a float, both are compared as
    /// the floats the kernel computes with.
    let internal compareNumbers (a: DatasetValue) (b: DatasetValue) : int option =
        match a, b with
        | DatasetValue.Float _, _
        | _, DatasetValue.Float _ -> Option.map2 compare (floatOf a) (floatOf b)
        | _ ->
            match exactOf a, exactOf b with
            | Some(x, s), Some(y, t) -> Some(compare (x * BigInteger.Pow(10I, t)) (y * BigInteger.Pow(10I, s)))
            | _ -> None

    /// A category's level, `None` for a value that is not one.
    let internal levelOf (value: DatasetValue) : string option =
        match value with
        | DatasetValue.Categorical s
        | DatasetValue.Text s -> Some s
        | DatasetValue.Bool b -> Some(if b then "true" else "false")
        | _ -> None

    /// A value as its exact text: a float in its round-trip form, a decimal
    /// as its digits.
    let internal text (value: DatasetValue) : string =
        match value with
        | DatasetValue.Float f -> f.ToString("R", CultureInfo.InvariantCulture)
        | DatasetValue.Int i -> string i
        | DatasetValue.Decimal digits -> digits
        | DatasetValue.Bool b -> if b then "true" else "false"
        | DatasetValue.Text s
        | DatasetValue.Categorical s -> s
        | DatasetValue.Timestamp t -> t.UtcDateTime.ToString("o", CultureInfo.InvariantCulture)
        | DatasetValue.Null -> "null"

    /// The policies `input` is withheld under where `declassified` names the
    /// inputs a surface withholds and admitted through a routine: sorted and
    /// distinct, and empty when the surface may show the input.
    let private withheldUnder (declassified: DeclassifiedInput list) (input: string) : string list =
        declassified
        |> List.filter (fun d -> d.Metric = input)
        |> List.collect _.Policies
        |> List.distinct
        |> List.sort

    /// One input's support as a certificate states it:
    /// `spend=[7,14]`, `region={north,south}` or `period_from=unbounded`; for
    /// an input `declassified` names, only that it lay inside and the
    /// policies it is withheld under, `spend=inside (withheld under terms)`.
    let statement (declassified: DeclassifiedInput list) (support: FitInputSupport) : string =
        match withheldUnder declassified support.Input, support.Range with
        | [], FitInputRange.Numeric(minimum, maximum) ->
            sprintf "%s=[%s,%s]" support.Input (text minimum) (text maximum)
        | [], FitInputRange.Levels levels -> sprintf "%s={%s}" support.Input (String.concat "," levels)
        | [], FitInputRange.Unbounded -> sprintf "%s=unbounded" support.Input
        | policies, _ -> sprintf "%s=inside (withheld under %s)" support.Input (String.concat "+" policies)

    /// The first value of `rows` outside `inputs`, input by input, then row
    /// by row; `None` when every value lies inside. A missing value, and an
    /// input the frame does not carry, are the scorer's to answer, not the
    /// support's.
    let breach
        (inputs: FitInputSupport list)
        (schema: DatasetSchema)
        (rows: DatasetRow list)
        : FitSupportBreach option =
        inputs
        |> List.tryPick (fun support ->
            schema.Columns
            |> List.tryFindIndex (fun c -> c.Name = support.Input)
            |> Option.bind (fun at ->
                rows
                |> List.map (fun row -> List.item at row.Cells)
                |> List.filter ((<>) DatasetValue.Null)
                |> List.tryPick (fun value ->
                    let name = support.Input

                    match support.Range with
                    | FitInputRange.Unbounded -> None
                    | FitInputRange.Levels levels ->
                        match levelOf value with
                        | Some level when List.contains level levels -> None
                        | Some level -> Some(FitSupportBreach.UnseenLevel(name, level))
                        | None -> Some(FitSupportBreach.Incomparable(name, text value))
                    | FitInputRange.Numeric(minimum, maximum) ->
                        match compareNumbers value minimum, compareNumbers value maximum with
                        | Some below, _ when below < 0 ->
                            Some(FitSupportBreach.BelowMinimum(name, text value, text minimum))
                        | _, Some above when above > 0 ->
                            Some(FitSupportBreach.AboveMaximum(name, text value, text maximum))
                        | Some _, Some _ -> None
                        | _ -> Some(FitSupportBreach.Incomparable(name, text value)))))

    /// `breach` as a surface that withholds the inputs `declassified` names
    /// may state it: unchanged for an input the surface may show, and
    /// `Withheld` for one it withholds.
    let redact (declassified: DeclassifiedInput list) (breach: FitSupportBreach) : FitSupportBreach =
        let withheld input direction =
            match withheldUnder declassified input with
            | [] -> breach
            | policies -> FitSupportBreach.Withheld(input, direction, policies)

        match breach with
        | FitSupportBreach.BelowMinimum(input, _, _) -> withheld input FitSupportDirection.Below
        | FitSupportBreach.AboveMaximum(input, _, _) -> withheld input FitSupportDirection.Above
        | FitSupportBreach.UnseenLevel(input, _) -> withheld input FitSupportDirection.UnseenLevel
        | FitSupportBreach.Incomparable(input, _) -> withheld input FitSupportDirection.Incomparable
        | FitSupportBreach.Withheld _ -> breach

    /// One line naming the breach.
    let describe (breach: FitSupportBreach) : string =
        match breach with
        | FitSupportBreach.BelowMinimum(input, value, minimum) ->
            sprintf "input '%s' is %s, below the minimum %s its training vintage held" input value minimum
        | FitSupportBreach.AboveMaximum(input, value, maximum) ->
            sprintf "input '%s' is %s, above the maximum %s its training vintage held" input value maximum
        | FitSupportBreach.UnseenLevel(input, level) ->
            sprintf "input '%s' is '%s', a level its training vintage never held" input level
        | FitSupportBreach.Incomparable(input, value) ->
            sprintf "input '%s' is %s, which is not of the kind its training values were" input value
        | FitSupportBreach.Withheld(input, direction, policies) ->
            let where =
                match direction with
                | FitSupportDirection.Below -> "below the least value its training vintage held"
                | FitSupportDirection.Above -> "above the greatest value its training vintage held"
                | FitSupportDirection.UnseenLevel -> "a level its training vintage never held"
                | FitSupportDirection.Incomparable -> "not of the kind its training values were"

            sprintf
                "input '%s' is %s; it is withheld here under %s, so neither its value nor the bound is stated"
                input
                where
                (String.concat ", " policies)

[<RequireQualifiedAccess>]
[<CompilationRepresentation(CompilationRepresentationFlags.ModuleSuffix)>]
module ComputeFitModelProvider =

    /// The provider's kind: the composite key's `ProviderId`.
    [<Literal>]
    let Kind = "fuaran.compute.fit"

    /// The seed a fit with no seeded step carries: none, spelled as zero,
    /// because the key's seed is an integer on the wire.
    [<Literal>]
    let NoSeed = 0L

    /// The column `Predict` appends: the scored value.
    [<Literal>]
    let PredictedColumn = "predicted"

    /// The format the stored artifact declares: the pipeline, the
    /// coefficients, the summary and the support.
    [<Literal>]
    let ArtifactFormat = "fuaran.compute.fit/v2"

    /// The earlier format, which records no support. Its artifacts still
    /// load and score; they declare no support.
    [<Literal>]
    let EarlierArtifactFormat = "fuaran.compute.fit/v1"

    /// The data type the artifact is stored under.
    [<Literal>]
    let ArtifactDataType = "toolup.model.compute-fit"

    /// The diagnostics an ungrouped fit reports, from its summary.
    let DeclaredGates = [ "n"; "df"; "rank"; "sigma"; "r2"; "deviance"; "iterations"; "converged" ]

    /// The metrics an evaluation reports.
    let DeclaredMetrics = [ "mae"; "mse"; "rmse"; "n" ]

    /// The provider version every key carries: the loaded Compute release
    /// and the artifact format, `<release>+<format>`.
    let ProviderVersion: string =
        let attribute =
            typeof<FitSpec>.Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()

        let release =
            match attribute with
            | null -> typeof<FitSpec>.Assembly.GetName().Version.ToString(3)
            | a ->
                match a.InformationalVersion.IndexOf '+' with
                | -1 -> a.InformationalVersion
                | at -> a.InformationalVersion.Substring(0, at)

        release + "+" + ArtifactFormat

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

    /// The seed `pipeline` states: its one `bootstrap` step's, or none. Total
    /// over `Transform`, so a seeded verb the algebra gains is a compile error
    /// here, never a draw no key records. A `kmeans` step is refused under
    /// every profile: the regressor pipeline runs again over the rows a score
    /// is given, and a clustering of those numbers its clusters afresh, so the
    /// coefficient of a training cluster would be read for another one.
    let private statedSeed (pipeline: Transform list) : Result<int64 option, ComputeFitRefusal> =
        let seedOf (step: Transform) =
            match step with
            | Bootstrap { Seed = Slot.Lit seed } -> Some(Ok seed)
            | Bootstrap { Seed = Slot.Param name } ->
                Some(
                    Error(
                        ComputeFitRefusal.NotAFit(
                            sprintf "its bootstrap step's seed is the parameter '%s', and a fit binds none" name
                        )
                    )
                )
            | KMeans _ ->
                Some(
                    Error(
                        ComputeFitRefusal.NotAFit
                            "it has a kmeans step, whose cluster numbers mean nothing from the training rows to the rows a score is given"
                    )
                )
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

        pipeline
        |> List.choose seedOf
        |> sequence
        |> Result.bind (fun seeds ->
            match seeds with
            | [] -> Ok None
            | [ seed ] -> Ok(Some seed)
            | _ ->
                Error(
                    ComputeFitRefusal.NotAFit
                        "it has more than one bootstrap step, and a fit's key records the seed of one"
                ))

    /// The seed the fit of `pipeline` is keyed by, where the request carries
    /// `requested`: the one both state and `profile` admits, or none.
    let private admittedSeed
        (profile: ModelPipelineProfile option)
        (pipeline: Transform list)
        (requested: int64)
        : Result<int64, ComputeFitRefusal> =
        statedSeed pipeline
        |> Result.bind (fun stated ->
            match stated, profile with
            | None, _ when requested = NoSeed -> Ok NoSeed
            | Some seed, Some profile when seed = requested && profile.Admits seed -> Ok seed
            | Some seed, _ when requested = NoSeed || requested = seed -> Error(ComputeFitRefusal.SeedNotNone seed)
            | _ -> Error(ComputeFitRefusal.SeedNotNone requested))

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

    /// A fit request for `pipeline` over `vintage`, carrying the seed its
    /// `bootstrap` step states and `NoSeed` where it has none. Whether a
    /// stated seed is admitted is the provider's to decide.
    let request
        (vintage: DatasetVersionRef)
        (pipeline: Transform list)
        (gates: GateSpec list)
        (submitter: SubmitterClass)
        : Result<FitRequest, ComputeFitRefusal> =
        spec pipeline
        |> Result.bind (fun specRef ->
            statedSeed pipeline
            |> Result.map (fun seed -> {
                ScopeId = vintage.ScopeId
                DatasetVersion = vintage
                SpecRef = specRef
                ProviderKind = Kind
                Seed = seed |> Option.defaultValue NoSeed
                Gates = gates
                SubmitterClass = submitter
            }))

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

    /// The kernel type of a dataset column. An integer column the pipeline
    /// reads is the kernel's 32-bit integer, the one it computes with; one it
    /// does not read is carried as its 64-bit integer, which holds every
    /// dataset integer exactly.
    let private kernelType (read: bool) (column: DatasetColumn) : ColumnType =
        match column.DType with
        | DatasetDType.Float -> FloatType
        | DatasetDType.Int when read -> IntType
        | DatasetDType.Int -> Int64Type
        | DatasetDType.Bool -> BoolType
        | DatasetDType.Text
        | DatasetDType.Categorical -> StringType
        | DatasetDType.Decimal -> DecimalType
        | DatasetDType.Timestamp -> TimestampType TimeUnit.Nanoseconds

    let private kernelCell
        (column: DatasetColumn)
        (ty: ColumnType)
        (value: DatasetValue)
        : Result<Cell, ComputeFitRefusal> =
        let outOfRange = Error(ComputeFitRefusal.ValueOutOfRange column.Name)

        match value with
        | DatasetValue.Null -> Ok Null
        | DatasetValue.Float f when Double.IsFinite f -> Ok(Float f)
        | DatasetValue.Float _ -> outOfRange
        | DatasetValue.Int i when ty = Int64Type -> Ok(Int64 i)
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

    /// A dataset frame as a kernel table, column for column, each column
    /// typed by whether `read` says the pipeline reads it.
    let private kernelTable
        (read: string -> bool)
        (schema: DatasetSchema)
        (rows: DatasetRow list)
        : Result<Table, ComputeFitRefusal> =
        schema.Columns
        |> List.mapi (fun i column ->
            let ty = kernelType (read column.Name) column

            rows
            |> List.map (fun row -> kernelCell column ty (List.item i row.Cells))
            |> sequence
            |> Result.map (fun cells -> column.Name, ty, cells))
        |> sequence
        |> Result.bind tableOf

    let private eval (steps: Transform list) (table: Table) : Result<Table, ComputeFitRefusal> =
        DataFrame.evalPipeline steps table
        |> Result.mapError (DataFrame.errorString >> ComputeFitRefusal.EvaluationFailed)

    let private cells (column: string) (table: Table) : Cell list =
        Table.tryColumn column table
        |> Option.map Column.toCells
        |> Option.defaultValue []

    // ---- the support ----

    /// The prediction of `fit` from the coefficient table `model`.
    let private predictStep (fit: FitSpec) (model: Table) : Transform =
        Predict {
            Fit = fit
            Model = PredictModel.Coefficients(Embedded model)
            Scale = PredictScale.Response
            Interval = None
        }

    /// The score's step as a walk reads it: the prediction of `fit`, over no
    /// coefficients.
    let private scoreStep (fit: FitSpec) : Transform =
        predictStep fit { Schema = []; Columns = [] }

    /// `steps` with every function call expanded, or `None` where the
    /// pipeline's functions do not expand.
    let private expanded (steps: Transform list) : Transform list option =
        match FnDef.expand steps with
        | Ok steps -> Some steps
        | Error _ -> None

    /// `true` where `step` may tell a column's type or values without naming
    /// it: a step that compares whole rows, and a sort whose key is a
    /// parameter, which names its column only once it is bound.
    let private readsEveryColumn (step: Transform) : bool =
        match step with
        | Distinct
        | Union _
        | Intersect _
        | Except _ -> true
        | Sort by -> by |> List.exists (fst >> Slot.tryLit >> Option.isNone)
        | Filter _
        | Project _
        | Derive _
        | GroupBy _
        | Join _
        | Window _
        | Pivot _
        | Unpivot _
        | Limit _
        | Define _
        | Fit _
        | Predict _
        | KMeans _
        | Bootstrap _ -> false

    /// Whether the fit or the score of `prefix` and `fit` reads the dataset
    /// column of a name: some step names it, or every column counts as read,
    /// where a step may see a column without naming it or the pipeline's
    /// functions do not expand. It is read from the pipeline alone, never
    /// from a vintage, so the fit and the score of one artifact give a column
    /// the same kernel type.
    let private readBy (prefix: Transform list) (fit: FitSpec) : string -> bool =
        match expanded (prefix @ [ Fit fit; scoreStep fit ]) with
        | Some steps when not (List.exists readsEveryColumn steps) ->
            let named = steps |> List.collect SchemaWalk.readsOf |> set
            named.Contains
        | Some _
        | None -> fun _ -> true

    /// The columns of `schema` the score of `prefix` and `fit` reads, in the
    /// order the steps read them: a column a step reads before any earlier
    /// step made a column of that name.
    let private scoredInputs (schema: Schema) (prefix: Transform list) (fit: FitSpec) : string list =
        let given = schema |> List.map _.Name |> set
        let steps = prefix @ [ scoreStep fit ]

        let _, _, read =
            expanded steps
            |> Option.defaultValue steps
            |> List.fold
                (fun (knowledge, made: Set<string>, read: string list) step ->
                    let fresh =
                        SchemaWalk.readsOf step
                        |> List.filter (fun name ->
                            given.Contains name && not (made.Contains name) && not (List.contains name read))

                    let before = SchemaWalk.names knowledge |> set
                    let after = SchemaWalk.ofTransform SchemaWalk.noSources knowledge step

                    let named =
                        match step with
                        | Derive(name, _) -> [ name ]
                        | Window spec -> [ spec.As ]
                        | _ -> []

                    let made' =
                        SchemaWalk.names after
                        |> List.filter (before.Contains >> not)
                        |> List.append named
                        |> set
                        |> Set.union made

                    after, made', read @ fresh)
                (SchemaWalk.ofSchema schema, Set.empty, [])

        read

    /// What the training rows held of every input the score reads; an input
    /// with no non-missing value is refused by name.
    let private supportOf
        (schema: DatasetSchema)
        (rows: DatasetRow list)
        (table: Table)
        (prefix: Transform list)
        (fit: FitSpec)
        : Result<FitInputSupport list, ComputeFitRefusal> =
        scoredInputs table.Schema prefix fit
        |> List.map (fun input ->
            let at = schema.Columns |> List.findIndex (fun c -> c.Name = input)

            let values =
                rows
                |> List.map (fun row -> List.item at row.Cells)
                |> List.filter ((<>) DatasetValue.Null)

            let extreme keep =
                values
                |> List.reduce (fun a b ->
                    match FitSupport.compareNumbers b a with
                    | Some c when keep c -> b
                    | _ -> a)

            match values, (List.item at schema.Columns).DType with
            | [], _ -> Error(ComputeFitRefusal.NoTrainingValues input)
            | _, DatasetDType.Int
            | _, DatasetDType.Float
            | _, DatasetDType.Decimal ->
                Ok {
                    Input = input
                    Range = FitInputRange.Numeric(extreme (fun c -> c < 0), extreme (fun c -> c > 0))
                }
            | _, DatasetDType.Categorical
            | _, DatasetDType.Text
            | _, DatasetDType.Bool ->
                Ok {
                    Input = input
                    Range =
                        FitInputRange.Levels(
                            values
                            |> List.choose FitSupport.levelOf
                            |> List.distinct
                            |> List.sortWith (fun a b -> String.CompareOrdinal(a, b))
                        )
                }
            | _, DatasetDType.Timestamp ->
                Ok {
                    Input = input
                    Range = FitInputRange.Unbounded
                })
        |> sequence

    let private supportJson (inputs: FitInputSupport list) : JVal =
        inputs
        |> List.map (fun support ->
            let input = "input", JStr support.Input

            match support.Range with
            | FitInputRange.Numeric(minimum, maximum) ->
                let dtype =
                    DatasetValue.dtypeOf minimum
                    |> Option.map DatasetDType.name
                    |> Option.defaultValue ""

                JObj [
                    input
                    "kind", JStr "numeric"
                    "dtype", JStr dtype
                    "minimum", JStr(FitSupport.text minimum)
                    "maximum", JStr(FitSupport.text maximum)
                ]
            | FitInputRange.Levels levels ->
                JObj [ input; "kind", JStr "levels"; "levels", JArr(levels |> List.map JStr) ]
            | FitInputRange.Unbounded -> JObj [ input; "kind", JStr "unbounded" ])
        |> JArr

    let private supportFrom (value: JVal) : FitInputSupport list option =
        let field (members: (string * JVal) list) name =
            List.tryFind (fst >> (=) name) members |> Option.map snd

        let text members name =
            match field members name with
            | Some(JStr s) -> Some s
            | _ -> None

        let number (dtype: string) (s: string) =
            match DatasetDType.parse dtype with
            | Some DatasetDType.Float ->
                match Double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture) with
                | true, f -> Some(DatasetValue.Float f)
                | _ -> None
            | Some DatasetDType.Int ->
                match Int64.TryParse(s, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture) with
                | true, i -> Some(DatasetValue.Int i)
                | _ -> None
            | Some DatasetDType.Decimal -> DatasetDecimal.tryParse s |> Option.map DatasetValue.Decimal
            | _ -> None

        let one (value: JVal) =
            match value with
            | JObj members ->
                let range =
                    match text members "kind" with
                    | Some "numeric" ->
                        match text members "dtype", text members "minimum", text members "maximum" with
                        | Some dtype, Some minimum, Some maximum ->
                            Option.map2
                                (fun a b -> FitInputRange.Numeric(a, b))
                                (number dtype minimum)
                                (number dtype maximum)
                        | _ -> None
                    | Some "levels" ->
                        match field members "levels" with
                        | Some(JArr levels) ->
                            let read =
                                levels
                                |> List.choose (function
                                    | JStr s -> Some s
                                    | _ -> None)

                            if read.Length = levels.Length then
                                Some(FitInputRange.Levels read)
                            else
                                None
                        | _ -> None
                    | Some "unbounded" -> Some FitInputRange.Unbounded
                    | _ -> None

                Option.map2 (fun input range -> { Input = input; Range = range }) (text members "input") range
            | _ -> None

        match value with
        | JArr inputs ->
            let read = inputs |> List.choose one

            if read.Length = inputs.Length then Some read else None
        | _ -> None

    // ---- the artifact ----

    /// The artifact's bytes: the pipeline, the coefficients, the summary and
    /// the support, in the canonical cross-host encoding.
    let private artifactBytes
        (pipelineText: string)
        (coefficients: Table)
        (summary: Table)
        (support: FitInputSupport list)
        =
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
                "support", supportJson support
            ]
            |> Canonical.tryWrite Rendering.CrossHost
            |> Result.map Encoding.UTF8.GetBytes
            |> Result.mapError ComputeFitRefusal.EvaluationFailed
        | Error e, _
        | _, Error e -> Error e

    let private sha256Hex (bytes: byte[]) =
        SHA256.HashData bytes |> Convert.ToHexStringLower

    /// The stored artifact read back, in either format: its pipeline,
    /// coefficients, summary and support.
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
            let tables pipeline support =
                table members "coefficients"
                |> Result.bind (fun c -> table members "summary" |> Result.map (fun s -> pipeline, c, s, support))

            match List.tryFind (fst >> (=) "format") members, List.tryFind (fst >> (=) "pipeline") members with
            | Some(_, JStr ArtifactFormat), Some(_, JStr pipeline) ->
                match List.tryFind (fst >> (=) "support") members |> Option.bind (snd >> supportFrom) with
                | Some inputs -> tables pipeline (FitSupport.Declared inputs)
                | None -> unavailable "its support is unreadable"
            | Some(_, JStr EarlierArtifactFormat), Some(_, JStr pipeline) ->
                tables pipeline (FitSupport.Undeclared EarlierArtifactFormat)
            | _ -> unavailable (sprintf "it is not a %s or %s artifact" ArtifactFormat EarlierArtifactFormat)
        | Ok _ -> unavailable "it is not an object"

    /// A figure of a kernel table the provider declares as a float: a
    /// statistic, or a 32-bit count. A 64-bit integer is not one, because a
    /// float does not hold every value of it, so it is never converted.
    let private number (cell: Cell) : float option =
        match cell with
        | Float f -> Some f
        | Int i -> Some(float i)
        | Bool b -> Some(if b then 1.0 else 0.0)
        | Decimal digits ->
            match Double.TryParse(digits, NumberStyles.Float, CultureInfo.InvariantCulture) with
            | true, f -> Some f
            | _ -> None
        | Int64 _
        | Null
        | Str _
        | Date _
        | Cell.Timestamp _ -> None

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
                |> List.choose CellRead.textWhereNull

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
    /// else a fit over the vintage, stored under its key. A specification
    /// with a seeded `bootstrap` step is fitted only under a `profile` that
    /// admits its seed, which its key then records.
    let fitUnder
        (profile: ModelPipelineProfile option)
        (datasets: IDatasetStore)
        (artifacts: IDataObjectStore)
        (request: FitRequest)
        : Async<Result<FitOutcome, ComputeFitRefusal>> =
        async {
            let read =
                readSpec request.SpecRef.SpecHash request.SpecRef.Payload
                |> Result.bind (fun (pipeline, prefix, fit) ->
                    admittedSeed profile pipeline request.Seed
                    |> Result.map (fun seed -> prefix, fit, seed))

            match read with
            | Error e -> return Error e
            | Ok(prefix, fit, seed) ->
                let key =
                    FitCompositeKey.compute
                        request.SpecRef.SpecHash
                        (DatasetVersionRef.key request.DatasetVersion)
                        seed
                        Kind
                        ProviderVersion

                let objectId = artifactObjectId key

                match! artifacts.Get(request.ScopeId, objectId) with
                | Ok(_, bytes) ->
                    return
                        readArtifact bytes
                        |> Result.map (fun (_, _, summary, _) -> outcomeOf key objectId bytes summary)
                | Error _ ->
                    let vintage = request.DatasetVersion

                    match! DatasetStore.readAll datasets vintage.ScopeId vintage.DatasetId vintage.Version with
                    | Error e -> return Error(ComputeFitRefusal.DatasetUnavailable(DatasetError.describe e))
                    | Ok(schema, rows) ->
                        let fitted =
                            kernelTable (readBy prefix fit) schema rows
                            |> Result.bind (fun table ->
                                match inexact table.Schema prefix fit with
                                | Some column -> Error(ComputeFitRefusal.NotExact column)
                                | None ->
                                    supportOf schema rows table prefix fit
                                    |> Result.bind (fun support ->
                                        fitTables prefix fit table
                                        |> Result.map (fun (coefficients, summary) -> coefficients, summary, support)))
                            |> Result.bind (fun (coefficients, summary, support) ->
                                artifactBytes request.SpecRef.Payload coefficients summary support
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

    /// `fitUnder` with no profile: every seed is refused.
    let fitWith
        (datasets: IDatasetStore)
        (artifacts: IDataObjectStore)
        (request: FitRequest)
        : Async<Result<FitOutcome, ComputeFitRefusal>> =
        fitUnder None datasets artifacts request

    // ---- scoring ----

    let private datasetType (input: DatasetSchema) (name: string) (ty: ColumnType) =
        let declared = input.Columns |> List.tryFind (fun c -> c.Name = name)

        match ty, declared with
        | FloatType, _ -> Ok DatasetDType.Float
        | IntType, _
        | Int64Type, _ -> Ok DatasetDType.Int
        | BoolType, _ -> Ok DatasetDType.Bool
        | DecimalType, _ -> Ok DatasetDType.Decimal
        | TimestampType _, _ -> Ok DatasetDType.Timestamp
        | StringType, Some c when c.DType = DatasetDType.Categorical -> Ok DatasetDType.Categorical
        | StringType, _ -> Ok DatasetDType.Text
        | DateType, _ -> Error(ComputeFitRefusal.ColumnUnsupported(name, ColumnType.tag ty))

    let private datasetValue (cell: Cell) (dtype: DatasetDType) : DatasetValue =
        match cell, dtype with
        | Null, _ -> DatasetValue.Null
        | Float f, _ -> DatasetValue.Float f
        | Int i, DatasetDType.Float -> DatasetValue.Float(float i)
        | Int i, _ -> DatasetValue.Int(int64 i)
        | Int64 i, _ -> DatasetValue.Int i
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

    /// The stored bytes of `artifact`, checked against its content hash.
    let private contentOf (artifacts: IDataObjectStore) (scopeId: string) (artifact: ArtifactRef) = async {
        match! artifacts.GetContent(scopeId, artifact.ContentHash) with
        | Error e -> return Error(ComputeFitRefusal.ArtifactUnavailable(sprintf "%A" e))
        | Ok bytes when sha256Hex bytes <> artifact.ContentHash ->
            return Error(ComputeFitRefusal.ArtifactUnavailable "its bytes do not hash to the artifact's content hash")
        | Ok bytes -> return Ok bytes
    }

    /// The support the stored `artifact` declares, or that it declares none.
    let support
        (artifacts: IDataObjectStore)
        (scopeId: string)
        (artifact: ArtifactRef)
        : Async<Result<FitSupport, ComputeFitRefusal>> =
        async {
            let! bytes = contentOf artifacts scopeId artifact

            return
                bytes
                |> Result.bind readArtifact
                |> Result.map (fun (_, _, _, declared) -> declared)
        }

    /// Score `rows` with the stored coefficients of the artifact `context`
    /// names, in either format; the scorer reads no support.
    let predictWith
        (artifacts: IDataObjectStore)
        (context: ScoreContext)
        (schema: DatasetSchema)
        (rows: DatasetRow list)
        : Async<Result<ScorePrediction, ComputeFitRefusal>> =
        async {
            match! contentOf artifacts context.ScopeId context.Artifact with
            | Error e -> return Error e
            | Ok bytes ->
                return
                    readArtifact bytes
                    |> Result.bind (fun (pipelineText, coefficients, _, _) ->
                        readSpec context.CompositeKey.SpecHash pipelineText
                        |> Result.map (fun (_, prefix, fit) -> prefix, fit, coefficients))
                    |> Result.bind (fun (prefix, fit, coefficients) ->
                        kernelTable (readBy prefix fit) schema rows
                        |> Result.bind (fun table ->
                            match inexact table.Schema prefix fit with
                            | Some column -> Error(ComputeFitRefusal.NotExact column)
                            | None -> eval (prefix @ [ predictStep fit coefficients ]) table))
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
                                Weight = None
                            }
                            {
                                Name = "mse"
                                Fn = Mean
                                Of = "__squared"
                                Weight = None
                            }
                            {
                                Name = "n"
                                Fn = Count
                                Of = "__error"
                                Weight = None
                            }
                        ]
                    )
                    Derive("rmse", ApplyFn(Sqrt, [ Col "mse" ]))
                ]

                kernelTable (fun _ -> true) frame frameRows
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
/// provider of a deployment. It holds the dataset store it fits from, the
/// data-object store its artifacts live in and the profile a seeded model
/// pipeline is admitted under, and nothing between calls. Scoring asks the
/// profile nothing: an artifact that is stored was admitted when it was fitted.
type ComputeFitModelProvider(datasets: IDatasetStore, artifacts: IDataObjectStore, profile: ModelPipelineProfile option)
    =

    /// A provider with no model-pipeline profile: it admits no seed.
    new(datasets: IDatasetStore, artifacts: IDataObjectStore) = ComputeFitModelProvider(datasets, artifacts, None)

    interface IModelFitProvider with
        member this.Capabilities = {
            ModelFitProviderCapabilities.none with
                Metrics = Some(this :> IModelEvaluationMetrics)
        }

        member _.Kind = ComputeFitModelProvider.Kind
        member _.ProviderVersion = ComputeFitModelProvider.ProviderVersion
        member _.DeclareGates() = ComputeFitModelProvider.DeclaredGates

        member _.Fit(request) = async {
            match! ComputeFitModelProvider.fitUnder profile datasets artifacts request with
            | Ok outcome -> return outcome
            | Error refusal when ComputeFitRefusal.isRetriable refusal -> return raise (ComputeFitRefused refusal)
            | Error refusal ->
                return
                    raise (ModelProviderRefusedException(ComputeFitRefusal.describe refusal, ComputeFitRefused refusal))
        }

    interface IModelScoreProvider with
        member _.Kind = ComputeFitModelProvider.Kind
        member _.ProviderVersion = ComputeFitModelProvider.ProviderVersion
        member _.RequiredInputColumns() = []

        member _.Predict(context, schema, rows) = async {
            match! ComputeFitModelProvider.predictWith artifacts context schema rows with
            | Ok prediction -> return Ok prediction
            | Error(ComputeFitRefusal.EvaluationFailed reason) -> return Error(ScoreError.InputSchemaMismatch reason)
            | Error refusal when ComputeFitRefusal.isRetriable refusal ->
                return
                    Error(ScoreError.ProviderFailed(ComputeFitModelProvider.Kind, ComputeFitRefusal.describe refusal))
            | Error refusal ->
                return
                    Error(ScoreError.ProviderRefused(ComputeFitModelProvider.Kind, ComputeFitRefusal.describe refusal))
        }

    interface IModelEvaluationMetrics with
        member _.EvaluateMetrics(predictionsSchema, predictions, actualsSchema, _actuals) = async {
            return ComputeFitModelProvider.evaluateMetricsOf predictionsSchema predictions actualsSchema
        }