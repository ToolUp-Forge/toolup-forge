// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.Platform.Tests.InProcess.MethodRegistryTests

// ─── The method registry and the method profile ──────────────────────
//
// A deployment registers method cards; each becomes one spec tool, an entry
// in the method profile's fragment and a page `describe_method` answers.
// What this pack pins:
//
//   1. **The profile is the tool list.** A registered card is a callable tool
//      and an entry in the fragment; an unregistered one is neither. A card
//      built in code, with an evaluator its component supplies, registers
//      like any other, and `FactsComposeOptions.Methods` declares its tools.
//   2. **Registration refuses by name**, every refusal together, and
//      registers nothing.
//   3. **A call is refused by the card's name with its remedy**: a missing,
//      mistyped or unadmitted argument, a precondition checked before any
//      read, one the evaluation refuses under, and a name the card does not
//      declare.
//   4. **Facts out under the card's identity**: an asserted row's method is
//      `Computed(card id, card version, parameter hash)`.
//   5. **`describe_method`** answers the examples the fragment omits.
//   6. **`evaluate_pipeline` is the first card**, with no observable change.
//   7. **Measurement**: the fragment's size per card, and the choose, call
//      and read accuracies over scripted analysis turns.
//   8. **The card is the specification's**: every card forge builds
//      round-trips through the package's codec, and the hash the package
//      names it by is the one its generated tool definition cites; the
//      schema each tool publishes is the one the card's typed parameters
//      give, unchanged for the assistant.
//   9. **A card registers from its wire text**: the corpus cards register
//      from a file, an embedded resource or a string through the package's
//      codec, rules and hash, and take the same door as a card built in code;
//      a tampered byte, a broken rule and an unreadable source are each
//      refused by name, beside forge's registration refusals.

open System
open System.Text.Json
open Expecto
open Fuaran.Core
open Fuaran.Compute
open ToolUp.Platform
open ToolUp.Platform.Grounding
open ToolUp.Platform.VectorKnowledgeTypes
open ToolUp.Platform.Infra
open ToolUp.Platform.Compose
open Fuaran.Facts
open ToolUp.Facts
open Fuaran.MethodCards
open ToolUp.Platform.Tests.KernelFixtures
open ToolUp.Platform.Tests.InProcess.FactRenderToolTests.RenderFixtures
open ToolUp.Platform.Tests.InProcess.PipelineToolTests.PipelineFixtures

// ─── A card built in code: the mean of one metric per subject ───────

[<Literal>]
let private MeanId = "test.subject_mean"

let private MeanHash = "sha256:" + String.replicate 64 "5"

let private metricInSlice: Condition = {
    Name = "MetricInSlice"
    Statement = "the metric averaged is one of the slice's metrics"
    Remedy = "add the metric to 'metrics', or average one of them"
    Check = None
}

let private enoughRows: Condition = {
    Name = "EnoughRows"
    Statement = "every subject has at least 'minRows' rows in the slice"
    Remedy = "widen the period range or lower 'minRows'"
    Check = None
}

let private noSubjects: Condition = {
    Name = "NoSubjects"
    Statement = "the slice names at least one subject"
    Remedy = "widen the subject prefix"
    Check = None
}

let private parameter (name: string) (meaning: string) (t: ParameterType) (required: bool) : Parameter = {
    Name = name
    Meaning = meaning
    Type = t
    Required = required
    Default = None
}

let private meanCard: Card = {
    Identity = {
        Id = MeanId
        Version = "1.0.0"
        DefinitionHash = MeanHash
        Binding = Binding.Routine
        Package = "ToolUp.Platform.Tests"
        Determinism = Determinism.Pinned
        Exactness = None
    }
    Meaning = {
        Summary = "Average one metric per subject over a slice, and assert each subject's mean as a fact."
        Answers = "What is each site's typical daily value?"
        Assumes = [ "the days are comparable" ]
    }
    Applicability = {
        Preconditions = [ metricInSlice; enoughRows ]
        DoesNotApply = [ "the metric is a stock, not a flow" ]
        Alternatives = [
            {
                Method = "evaluate_pipeline"
                PreferWhen = "the question is a total, not a mean"
            }
        ]
        Choice = Choice.Mechanical
    }
    Signature = {
        ToolName = "subject_mean"
        Parameters = [
            parameter "metric" "The metric to average." (ParameterType.String []) true
            {
                parameter "minRows" "The fewest rows a subject may have." (ParameterType.Integer(Some 1, Some 10)) false with
                    Default = Some(DefaultValue.Integer 2)
            }
            {
                parameter "scale" "The unit the mean is stated in." (ParameterType.String [ "unit"; "thousands" ]) false with
                    Default = Some(DefaultValue.String "unit")
            }
        ]
        Roles = []
        Seed = None
        Refusals = [ noSubjects ]
    }
    Outputs = {
        Tables = [
            {
                Name = "means"
                Meaning = "One row per subject."
                Columns = [
                    {
                        Name = "mean"
                        Meaning = "The subject's mean."
                    }
                ]
            }
        ]
        Diagnostics = [
            {
                Name = "rows"
                Meaning = "The rows each mean reads."
                Healthy = "at least 7 reads as stable; fewer as indicative"
                Bands = [
                    {
                        AtLeast = 7.0
                        Reads = "BAND-STABLE"
                        Healthy = true
                    }
                    {
                        AtLeast = 0.0
                        Reads = "BAND-INDICATIVE"
                        Healthy = false
                    }
                ]
            }
        ]
        Warnings = []
    }
    Interpretation = {
        Rules = [ "a mean over fewer than seven days is indicative" ]
        Say = [ "the mean of <metric> per subject over the period" ]
        NeverSay = [ "a trend: a mean has none" ]
    }
    Presentation = {
        Blocks = [ "table" ]
        BaseCard = None
    }
    Examples = [
        {
            Title = "Mean daily revenue per site"
            Call =
                match
                    Wire.read
                        """{"table":"daily-trade","period_from":"2026-10-01","period_to":"2026-10-04","metrics":["revenue"],"metric":"revenue"}"""
                with
                | Ok call -> call
                | Error reason -> failwith reason
            Result = "Two rows: north>s1 and north>s2."
            Explanation = "EXAMPLE-ONLY-TEXT: each row is a site's mean over three days."
        }
    ]
}

let private textArg (call: MethodCall) (name: string) : string =
    call.Arguments |> Map.find name |> _.GetString()

let private meanEvaluator: MethodEvaluator = {
    DefinitionHash = MeanHash
    Checks =
        Map.ofList [
            metricInSlice.Name, (fun call -> List.contains (textArg call "metric") call.Slice.Metrics)
        ]
    Asserts = [ "subject_mean" ]
    Evaluate =
        fun read call -> async {
            let metric = textArg call "metric"
            let minRows = (Map.find "minRows" call.Arguments).GetInt32()

            let pipeline = [
                GroupBy(
                    [ FactBrowseSlice.SubjectColumn ],
                    [
                        {
                            Name = "mean"
                            Fn = Mean
                            Of = metric
                            Weight = None
                        }
                        {
                            Name = "rows"
                            Fn = Count
                            Of = FactBrowseSlice.RowColumn
                            Weight = None
                        }
                    ]
                )
                Transform.sortBy [ FactBrowseSlice.SubjectColumn, Asc ]
            ]

            let request: PipelineToolRequest = {
                TableId = call.Slice.TableId
                PeriodFrom = call.Slice.PeriodFrom
                PeriodTo = call.Slice.PeriodTo
                PathPrefix = call.Slice.SubjectPrefix
                Metrics = call.Slice.Metrics
                Pipeline = DataFrameCodec.encodePipeline pipeline
            }

            match PipelineTool.evaluate request pipeline read.Slice read.ReadAt with
            | Error _ -> return Error "NoSubjects"
            | Ok result when result.Rows = 0 -> return Error "NoSubjects"
            | Ok result ->
                let tooFew =
                    match ColumnCodec.decode result.Table with
                    | Ok(Embedded table) ->
                        cells "rows" table
                        |> List.exists (fun c ->
                            match c with
                            | Int n -> n < minRows
                            | Int64 n -> n < int64 minRows
                            | Null
                            | Float _
                            | Decimal _
                            | Bool _
                            | Str _
                            | Date _
                            | Timestamp _ -> true)
                    | _ -> true

                if tooFew then
                    return Error "EnoughRows"
                else
                    match
                        PipelineAssertion.rowsOf MeanId read.Registry read.Slice result {
                            Column = "mean"
                            AsMetric = "subject_mean"
                            Level = "site"
                        }
                    with
                    | Error _ -> return Error "Undocumented"
                    | Ok rows ->
                        return
                            Ok {
                                Result = {
                                    Table = result.Table
                                    Rows = result.Rows
                                    Columns = result.Columns
                                    Withheld = result.Withheld
                                    Facts = rows
                                }
                                Summary = sprintf "Averaged %d subject(s)." result.Rows
                            }
        }
}

let private meanBinding () = MethodTool.bind meanCard meanEvaluator

let private registered (bindings: MethodBinding list) : MethodProfile =
    match MethodRegistry.register bindings with
    | Ok profile -> profile
    | Error refusals -> failtestf "registration refused: %A" refusals

let private refusalsOf (bindings: MethodBinding list) : MethodRegistrationRefusal list =
    match MethodRegistry.register bindings with
    | Ok _ -> failtest "expected the registration to be refused"
    | Error refusals -> refusals

// ─── Fixtures ────────────────────────────────────────────────────────

let private meanRegistry: IMetricRegistry =
    let registration (id: string) (producing: string option) : MetricRegistration = {
        Module = "trade"
        Definition = {
            metric id id "GBP" "currency" "N2" with
                Direction = HigherIsBetter
                ProducingOperation = producing
                RollUp = Some(Additive(DecimalText.ofDecimal 0.01m))
        }
    }

    MetricRegistry.build [ registration "revenue" None; registration "subject_mean" (Some MeanId) ] [
        {
            SubjectRegistration.Module = "trade"
            Definition = {
                Id = "sites"
                Name = "Sites"
                Levels = [ "region"; "site" ]
                Calendar = None
            }
        }
    ]

let private meanWorld () : World =
    let w = world ()

    {
        w with
            Deps = {
                w.Deps with
                    Registry = Some meanRegistry
            }
    }

/// The arguments: daily-trade revenue over the three seeded days, then
/// `own` (the method's arguments, a JSON object body without braces).
let private meanArgs (own: string) : string =
    sprintf
        """{"table":"%s","period_from":"%s","period_to":"%s","metrics":["revenue"]%s}"""
        trade.Id
        (day1.ToString "yyyy-MM-dd")
        ((day1.AddDays 3.0).ToString "yyyy-MM-dd")
        (if own = "" then "" else "," + own)

let private toolOf (profile: MethodProfile) (name: string) : MethodToolBuild =
    profile.Tools
    |> List.tryFind (fun t -> t.Definition.Name = name)
    |> Option.defaultWith (fun () -> failtestf "no tool '%s'" name)

let private answerText (w: World) (profile: MethodProfile) (name: string) (args: string) : string =
    (toolOf profile name).Answer w.Deps w.Scope "u" args |> Async.RunSynchronously

/// The parameter hash the package gives a call of a card that reads no
/// role and checks no data condition.
let private resolvedHash (card: Card) (call: string) : string =
    match Wire.read call with
    | Error reason -> failtestf "the call is not JSON: %s" reason
    | Ok call ->
        match Validator.validate card { Rows = 0; Columns = [] } call with
        | Ok resolved -> Validator.paramHash card resolved
        | Error refusals -> failtestf "the call is refused: %A" refusals

let private factsApp () : ServerApp =
    {
        ServerApp.empty with
            Config = {
                ServerConfig.defaults with
                    Stores = {
                        ServerConfig.defaults.Stores with
                            FactStore = FeatureMode.Enabled
                    }
            }
    }
    |> FactsCompose.withOptions FactsComposeOptions.defaults

// ─── 1. The profile is the tool list ────────────────────────────────

let private otherCard: Card = {
    meanCard with
        Identity = {
            meanCard.Identity with
                Id = "test.unregistered"
        }
        Signature = {
            meanCard.Signature with
                ToolName = "unregistered_method"
        }
}

let private profileTests =
    testList "the profile is the tool list" [
        test "a card built in code is a callable tool and an entry in the fragment; one not registered is neither" {
            let profile = registered [ meanBinding () ]

            Expect.equal
                (profile.Tools |> List.map _.Definition.Name)
                [ "subject_mean"; MethodProfile.DescribeName ]
                "one tool per card, then describe_method"

            Expect.stringContains
                profile.Fragment
                "subject_mean (test.subject_mean 1.0.0): Average one metric per subject"
                "its entry"

            Expect.stringContains
                profile.Fragment
                "Applies when: the metric averaged is one of the slice's metrics"
                "when it applies"

            Expect.stringContains profile.Fragment "Never say: a trend: a mean has none." "how to read it"

            match PromptFragment.generate meanCard with
            | Ok(JObj members) ->
                match members |> List.tryFind (fun (k, _) -> k = "text") with
                | Some(_, JStr text) ->
                    Expect.stringContains profile.Fragment text "the entry is the package's fragment"
                | other -> failtestf "the fragment carries no text: %A" other
            | other -> failtestf "the fragment did not generate: %A" other

            Expect.isFalse (profile.Fragment.Contains "unregistered") "an unregistered card is not in the fragment"

            Expect.isFalse
                (profile.Tools
                 |> List.exists (fun t -> t.Definition.Name = otherCard.Signature.ToolName))
                "nor callable"

            let w = meanWorld ()

            Expect.stringStarts
                (answerText w profile MethodProfile.DescribeName """{"method":"test.unregistered"}""")
                "describe_method refused the request: no method 'test.unregistered' is registered"
                "nor describable"
        }

        test "the generated declaration: the meaning, the slice arguments, then the card's own" {
            let d = (toolOf (registered [ meanBinding () ]) "subject_mean").Definition

            Expect.equal
                d.Description
                (meanCard.Meaning.Summary + " It answers: " + meanCard.Meaning.Answers)
                "the meaning paragraph"

            Expect.equal
                (d.Parameters |> List.map _.Name)
                [
                    "table"
                    "period_from"
                    "period_to"
                    "path_prefix"
                    "metrics"
                    "metric"
                    "minRows"
                    "scale"
                ]
                "slice, then the card's"

            let minRows = d.Parameters |> List.find (fun p -> p.Name = "minRows")

            Expect.equal minRows.Description "The fewest rows a subject may have." "its meaning"

            Expect.stringContains minRows.Type "\"minimum\":1,\"maximum\":10,\"default\":2" "range and default"

            Expect.equal minRows.Default (Some "2") "the default"

            Expect.stringContains
                (d.Parameters |> List.find (fun p -> p.Name = "scale")).Type
                "\"enum\":[\"unit\",\"thousands\"]"
                "the closed set"

            Expect.equal
                d.Effects
                (ToolEffectDeclaration.declare [ ReadFacts; ComputeFacts; WriteState FactEvents.SourceModule ])
                "it asserts, so it declares the write"
        }

        test "the published schema is the package's generated property for each argument, verbatim" {
            let d = (toolOf (registered [ meanBinding () ]) "subject_mean").Definition

            let parameter name description (schema: string) required defaultValue : ToolParameterSchema = {
                Name = name
                Type = schema
                Description = description
                Required = required
                Default = defaultValue
            }

            Expect.equal
                (d.Parameters |> List.skip SpecTool.sliceParameters.Length)
                [
                    parameter
                        "metric"
                        "The metric to average."
                        """{"type":"string","description":"The metric to average."}"""
                        true
                        None
                    parameter
                        "minRows"
                        "The fewest rows a subject may have."
                        """{"type":"integer","description":"The fewest rows a subject may have.","minimum":1,"maximum":10,"default":2}"""
                        false
                        (Some "2")
                    parameter
                        "scale"
                        "The unit the mean is stated in."
                        """{"type":"string","description":"The unit the mean is stated in.","enum":["unit","thousands"],"default":"unit"}"""
                        false
                        (Some "\"unit\"")
                ]
                "each argument's shape, description and default as the package generates them"

            match ToolDefinition.generate meanCard with
            | Ok(JObj members) ->
                match members |> List.tryFind (fun (k, _) -> k = "inputSchema") with
                | Some(_, JObj schema) ->
                    match schema |> List.tryFind (fun (k, _) -> k = "properties") with
                    | Some(_, JObj properties) ->
                        for name, property in properties do
                            let published = d.Parameters |> List.find (fun p -> p.Name = name)

                            Expect.equal
                                (Some published.Type)
                                (Wire.write property |> Result.toOption)
                                $"'%s{name}' is the generated property"
                    | other -> failtestf "the schema carries no properties: %A" other
                | other -> failtestf "the tool definition carries no input schema: %A" other
            | other -> failtestf "the tool definition did not generate: %A" other
        }

        test "no card: an empty fragment and no tool" {
            let profile = registered []
            Expect.equal profile.Fragment "" "nothing to say"
            Expect.isEmpty profile.Tools "nothing to call"

            Expect.equal
                (factsApp ()
                 |> FactsCompose.withOptions {
                     FactsComposeOptions.defaults with
                         Methods = Some profile
                 })
                    .AITools.Length
                (factsApp ()).AITools.Length
                "the composition is unchanged"
        }

        test "Methods declares every tool beside the fact tools, and refuses a name already declared" {
            let profile = registered [ meanBinding () ]

            let names =
                (factsApp ()
                 |> FactsCompose.withOptions {
                     FactsComposeOptions.defaults with
                         Methods = Some profile
                 })
                    .AITools
                |> List.map (fun (d, _) -> d.Name)

            Expect.contains names "subject_mean" "the card's tool"
            Expect.contains names MethodProfile.DescribeName "describe_method"
            Expect.contains names "query_facts" "beside the fact tools"

            Expect.throws
                (fun () ->
                    factsApp ()
                    |> FactsCompose.withOptions {
                        FactsComposeOptions.defaults with
                            Methods = Some profile
                    }
                    |> FactsCompose.withOptions {
                        FactsComposeOptions.defaults with
                            Methods = Some profile
                    }
                    |> ignore)
                "a tool name declared twice"

            Expect.isEmpty
                (ServerApp.empty
                 |> FactsCompose.withOptions {
                     FactsComposeOptions.defaults with
                         Methods = Some profile
                 })
                    .AITools
                "no fact store: nothing"
        }
    ]

// ─── 2. Registration refuses by name ────────────────────────────────

let private withSignature (f: Signature -> Signature) (card: Card) = {
    card with
        Signature = f card.Signature
}

let private registrationTests =
    testList "registration refuses by name" [
        test "a default of another type, a default outside its bounds, a reserved parameter" {
            let card =
                meanCard
                |> withSignature (fun s -> {
                    s with
                        Parameters = [
                            parameter "metric" "m" (ParameterType.String []) true
                            {
                                parameter "minRows" "n" (ParameterType.Integer(Some 1, Some 10)) false with
                                    Default = Some(DefaultValue.String "two")
                            }
                            {
                                parameter "scale" "s" (ParameterType.Integer(Some 1, Some 10)) false with
                                    Default = Some(DefaultValue.Integer 20)
                            }
                            parameter "table" "t" (ParameterType.String []) false
                        ]
                })

            Expect.equal
                (refusalsOf [ MethodTool.bind card meanEvaluator ])
                [
                    MethodRegistrationRefusal.DefaultDoesNotFit(MeanId, "minRows", "it is not a integer")
                    MethodRegistrationRefusal.ParameterNameReserved(MeanId, "table")
                    MethodRegistrationRefusal.CardInvalid(
                        MeanId,
                        {
                            Name = "CardInvalid"
                            Remedy = "the default does not match the argument's type"
                            At = "card.signature.parameters[1].default"
                        }
                    )
                    MethodRegistrationRefusal.CardInvalid(
                        MeanId,
                        {
                            Name = "CardInvalid"
                            Remedy = "the default is outside the admissible range"
                            At = "card.signature.parameters[2].default"
                        }
                    )
                ]
                "every refusal, together: forge's by name, the specification's by its path"
        }

        test "a card the specification refuses is refused by the path of each rule it breaks" {
            let card =
                {
                    meanCard with
                        Identity = {
                            meanCard.Identity with
                                Version = "1"
                                DefinitionHash = "sha256:subject-mean-kernel-1"
                        }
                }
                |> withSignature (fun s -> { s with ToolName = "Subject Mean" })

            Expect.equal
                (refusalsOf [
                    MethodTool.bind card {
                        meanEvaluator with
                            DefinitionHash = "sha256:subject-mean-kernel-1"
                    }
                 ]
                 |> List.map (function
                     | MethodRegistrationRefusal.CardInvalid(id, refusal) -> id, refusal.Name, refusal.At
                     | other -> failtestf "expected only the specification's refusals, got %A" other))
                [
                    MeanId, "CardInvalid", "card.identity.version"
                    MeanId, "CardInvalid", "card.identity.definitionHash"
                    MeanId, "CardInvalid", "card.signature.toolName"
                ]
                "its version, its definition hash and its tool name, each by its path"
        }

        test "a definition hash its evaluator does not implement is unbound" {
            Expect.equal
                (refusalsOf [
                    MethodTool.bind meanCard {
                        meanEvaluator with
                            DefinitionHash = "sha256:other"
                    }
                ])
                [
                    MethodRegistrationRefusal.DefinitionHashUnbound(MeanId, MeanHash, "sha256:other")
                ]
                "unbound"
        }

        test "a repeated id and a repeated tool name, describe_method's among them" {
            let describeNamed =
                {
                    otherCard with
                        Identity = {
                            otherCard.Identity with
                                Id = "test.third"
                        }
                }
                |> withSignature (fun s -> {
                    s with
                        ToolName = MethodProfile.DescribeName
                })

            Expect.equal
                (refusalsOf [ meanBinding (); meanBinding (); MethodTool.bind describeNamed meanEvaluator ])
                [
                    MethodRegistrationRefusal.DuplicateId MeanId
                    MethodRegistrationRefusal.DuplicateToolName("test.third", MethodProfile.DescribeName)
                    MethodRegistrationRefusal.DuplicateToolName(MeanId, "subject_mean")
                ]
                "each by name"
        }

        test "conditions: a name the door refuses with, a repeated one, a two-line remedy, a check for none" {
            let card = {
                meanCard with
                    Applicability = {
                        meanCard.Applicability with
                            Preconditions = [
                                { metricInSlice with Name = "NoFacts" }
                                { enoughRows with Remedy = "one\ntwo" }
                            ]
                    }
                    Signature = {
                        meanCard.Signature with
                            Refusals = [ enoughRows ]
                    }
            }

            Expect.equal
                (refusalsOf [ MethodTool.bind card meanEvaluator ])
                [
                    MethodRegistrationRefusal.ConditionNameInvalid(MeanId, "NoFacts")
                    MethodRegistrationRefusal.ConditionTextInvalid(MeanId, "EnoughRows")
                    MethodRegistrationRefusal.CheckUndeclared(MeanId, "MetricInSlice")
                    MethodRegistrationRefusal.CardInvalid(
                        MeanId,
                        {
                            Name = "CardInvalid"
                            Remedy = "the condition 'EnoughRows' is declared more than once"
                            At = "card"
                        }
                    )
                ]
                "each by name, the repetition by the specification's rule"
        }

        test "a card over a spec tool must carry the tool's operation and version" {
            let card = {
                PipelineCard.cardOf PipelineTool.definition with
                    Identity = {
                        (PipelineCard.cardOf PipelineTool.definition).Identity with
                            Version = "0.0.1"
                    }
            }

            Expect.equal
                (refusalsOf [
                    MethodTool.ofSpecTool card PipelineCard.DefinitionHash None (PipelineTool.specToolUnder None)
                ])
                [
                    MethodRegistrationRefusal.IdentityUnbound(
                        PipelineTool.OperationId,
                        "0.0.1",
                        PipelineTool.OperationId,
                        PipelineTool.ComputeVersion
                    )
                ]
                "unbound"
        }

        test "every refusal reads as one sentence" {
            for refusal in
                [
                    MethodRegistrationRefusal.NoMeaning MeanId
                    MethodRegistrationRefusal.DefaultDoesNotFit(MeanId, "minRows", "it is not a integer")
                    MethodRegistrationRefusal.CardInvalid(
                        MeanId,
                        {
                            Name = "CardInvalid"
                            Remedy = "a version is three dot-separated numbers"
                            At = "card.identity.version"
                        }
                    )
                ] do
                let text = MethodRegistrationRefusal.describe refusal
                Expect.isFalse (String.IsNullOrWhiteSpace text || text.Contains '\n') $"%A{refusal}"
        }
    ]

// ─── 3. A call is refused by the card's name ────────────────────────

let private callTests =
    testList "a call is refused by the card's name with its remedy" [
        test "argument refusals come back together, before any read" {
            let w = meanWorld ()
            let profile = registered [ meanBinding () ]

            Expect.equal
                (answerText w profile "subject_mean" (meanArgs "\"minRows\":\"two\",\"scale\":\"millions\""))
                "subject_mean refused the request for 3 reasons: (1) method 'test.subject_mean': the method requires the argument 'metric' (at call.metric); (2) method 'test.subject_mean': 'minRows' is integer, and the call gave a string (at call.minRows); (3) method 'test.subject_mean': 'scale' is one of unit, thousands (at call.scale)."
                "missing, mistyped, not admitted: each by the package's remedy and path"
        }

        test "an argument outside its parameter's bounds is refused by the specification's name" {
            let w = meanWorld ()
            let profile = registered [ meanBinding () ]

            Expect.equal
                (answerText w profile "subject_mean" (meanArgs "\"metric\":\"revenue\",\"minRows\":20"))
                "subject_mean refused the request: method 'test.subject_mean': 'minRows' admits from 1 to 10 (at call.minRows)."
                "out of range, before any read"

            Expect.equal
                ((MethodRefusal.Specification(
                    MeanId,
                    {
                        Name = "ArgumentOutOfRange"
                        Remedy = "'minRows' admits 1 to 10"
                        At = "call.minRows"
                    }
                )
                :> ISpecRefusal)
                    .Name)
                "ArgumentOutOfRange"
                "named as the specification names it"
        }

        test "a judgement card refuses a call that sets the judged argument without its evidence" {
            let judged = {
                Name = "ScaleJudged"
                Statement = "a chosen scale cites the exploration that chose it"
                Remedy = "pass 'evidence' with the exploration's reference, or omit 'scale'"
                Check = None
            }

            let card =
                {
                    meanCard with
                        Applicability = {
                            meanCard.Applicability with
                                Choice = Choice.Judgement("scale", "evidence", judged)
                        }
                }
                |> withSignature (fun s -> {
                    s with
                        Parameters =
                            s.Parameters
                            @ [
                                parameter
                                    "evidence"
                                    "The exploration that chose the scale."
                                    (ParameterType.String [])
                                    false
                            ]
                })

            let w = meanWorld ()
            let profile = registered [ MethodTool.bind card meanEvaluator ]

            Expect.equal
                (answerText w profile "subject_mean" (meanArgs "\"metric\":\"revenue\",\"scale\":\"thousands\""))
                "subject_mean refused the request: method 'test.subject_mean': a chosen scale cites the exploration that chose it; pass 'evidence' with the exploration's reference, or omit 'scale' (at call.scale)."
                "by the judgement's condition"

            Expect.isFalse
                ((answerText
                    w
                    profile
                    "subject_mean"
                    (meanArgs "\"metric\":\"revenue\",\"scale\":\"thousands\",\"evidence\":\"exploration-1\""))
                    .Contains
                    "refused the request")
                "with its evidence the call runs"

            Expect.stringContains
                profile.Fragment
                "Choice: a judgement; propose, and let the user decide. a chosen scale cites the exploration that chose it"
                "the fragment says what a judgement needs"
        }

        test "a card's data roles are one argument, declared after the card's own and checked like them" {
            let card =
                meanCard
                |> withSignature (fun s -> {
                    s with
                        Roles = [
                            {
                                Role = Role.Group
                                Meaning = "The column that groups the subjects."
                                Required = true
                                Many = false
                                Levels = []
                            }
                        ]
                })

            let w = meanWorld ()
            let profile = registered [ MethodTool.bind card meanEvaluator ]
            let d = (toolOf profile "subject_mean").Definition

            Expect.equal
                (d.Parameters |> List.map _.Name |> List.last)
                "roles"
                "the roles follow the card's own arguments"

            Expect.equal
                (answerText w profile "subject_mean" (meanArgs "\"metric\":\"revenue\""))
                "subject_mean refused the request: method 'test.subject_mean': the method reads a 'group' column: The column that groups the subjects. (at call.roles.group)."
                "a required role is refused by its name when the call binds none"

            Expect.stringContains
                (answerText w profile "subject_mean" (meanArgs "\"metric\":\"revenue\",\"roles\":3"))
                "'roles'"
                "a roles argument that is not an object is refused by name"
        }

        test "a precondition checked before the read refuses by its name" {
            let w = meanWorld ()
            let profile = registered [ meanBinding () ]

            Expect.equal
                (answerText w profile "subject_mean" (meanArgs "\"metric\":\"margin\""))
                "subject_mean refused the request: method 'test.subject_mean' requires that the metric averaged is one of the slice's metrics; add the metric to 'metrics', or average one of them."
                "the card's condition and remedy"

            Expect.equal
                ((MethodRefusal.Unmet(MeanId, metricInSlice) :> ISpecRefusal).Name)
                "MetricInSlice"
                "named by the card"
        }

        test "a precondition on the data is the evaluation's, under the card's name" {
            let w = meanWorld ()
            let profile = registered [ meanBinding () ]

            Expect.stringContains
                (answerText w profile "subject_mean" (meanArgs "\"metric\":\"revenue\",\"minRows\":5"))
                "requires that every subject has at least 'minRows' rows in the slice; widen the period range or lower 'minRows'"
                "three days each, five asked for"
        }

        test "a name the card does not declare is refused as undeclared" {
            let w = meanWorld ()

            let profile =
                registered [
                    MethodTool.bind meanCard {
                        meanEvaluator with
                            Evaluate = fun _ _ -> async.Return(Error "Mystery")
                    }
                ]

            Expect.stringContains
                (answerText w profile "subject_mean" (meanArgs "\"metric\":\"revenue\""))
                "refused the call as 'Mystery', which its card does not declare"
                "undeclared"
        }
    ]

// ─── 4. Facts out under the card's identity ─────────────────────────

let private factTests =
    testList "facts out under the card's identity" [
        test "an asserted row's method is the card's id, version and parameter hash" {
            let w = meanWorld ()
            let profile = registered [ meanBinding () ]
            let text = answerText w profile "subject_mean" (meanArgs "\"metric\":\"revenue\"")

            use document = JsonDocument.Parse text
            let root = document.RootElement
            let facts = root.GetProperty("asserted").GetProperty("facts")
            Expect.equal (facts.GetArrayLength()) 2 "one fact per site"

            let paramHash =
                resolvedHash meanCard """{"metric":"revenue","minRows":2,"scale":"unit"}"""

            let expected = ResultEnvelope.factMethod meanCard paramHash
            Expect.equal expected (Computed(MeanId, "1.0.0", paramHash)) "the card's id and version"

            for f in facts.EnumerateArray() do
                let stored =
                    w.Deps.Store.Get(w.Scope, f.GetProperty("factId").GetString())
                    |> FactStoreResult.orRaiseAsync
                    |> Async.RunSynchronously

                match stored with
                | Some fact -> Expect.equal fact.Method expected "the card's identity, the defaults hashed in"
                | None -> failtest "the asserted fact is stored"

            let summary =
                JsonDocument.Parse(root.GetProperty("summary").GetString()).RootElement

            let envelope = summary.GetProperty "envelope"
            let method = envelope.GetProperty "method"
            Expect.equal (method.GetProperty("operation").GetString()) MeanId "the method named"

            Expect.equal (method.GetProperty("paramHash").GetString()) paramHash "the call's content address"

            Expect.equal
                (method.GetProperty("fact").GetProperty("method").GetProperty("paramHash").GetString())
                paramHash
                "the envelope's Fact projection is the asserted facts' method"

            Expect.isTrue
                (Wire.isAddress (method.GetProperty("vintage").GetString()))
                "the vintage is the gated slice's content address"

            Expect.equal (envelope.GetProperty("tables").GetArrayLength()) 0 "no table: the figures are the result's"

            Expect.equal
                (summary.GetProperty("diagnostics").[0].GetProperty("healthy").GetString())
                "at least 7 reads as stable; fewer as indicative"
                "the diagnostics' healthy ranges"

            Expect.equal
                (envelope.GetProperty("interpretation").GetProperty("neverSay").[0].GetString())
                "a trend: a mean has none"
                "the reading rules"
        }

        test "two calls that resolve alike are one call: a default written or left to it asserts the same facts" {
            let w = meanWorld ()
            let profile = registered [ meanBinding () ]

            answerText w profile "subject_mean" (meanArgs "\"metric\":\"revenue\"")
            |> ignore

            let again =
                answerText w profile "subject_mean" (meanArgs "\"scale\":\"unit\",\"minRows\":2,\"metric\":\"revenue\"")

            use document = JsonDocument.Parse again
            let asserted = document.RootElement.GetProperty "asserted"
            Expect.equal (asserted.GetProperty("newFacts").GetInt32()) 0 "nothing new"
            Expect.equal (asserted.GetProperty("unchanged").GetInt32()) 2 "the same two facts"
        }
    ]

// ─── 5. describe_method ─────────────────────────────────────────────

let private describeTests =
    testList "describe_method" [
        test "it answers the examples the fragment omits" {
            let w = meanWorld ()
            let profile = registered [ meanBinding () ]

            let page =
                answerText w profile MethodProfile.DescribeName """{"method":"test.subject_mean"}"""

            Expect.stringContains page "EXAMPLE-ONLY-TEXT" "the worked example"
            Expect.stringContains page "at least 7 reads as stable" "the healthy range"
            Expect.stringContains page "BAND-STABLE" "the diagnostic's bands"
            Expect.stringContains page "subject_mean" "the derived metric its evaluator asserts"
            Expect.isFalse (profile.Fragment.Contains "BAND-STABLE") "bands are the page's, not the prompt's"
            Expect.isFalse (profile.Fragment.Contains "EXAMPLE-ONLY-TEXT") "never in the prompt"

            Expect.stringStarts
                (answerText w profile MethodProfile.DescribeName "{}")
                "describe_method refused the request: name the method as 'method', one of 'test.subject_mean'."
                "a call naming nothing"
        }
    ]

// ─── 6. evaluate_pipeline is the first card ─────────────────────────

let private pipelineTests =
    testList "evaluate_pipeline as a card" [
        test "the generated declaration is the shipped one, in both forms" {
            let plain = registered [ PipelineCard.binding None false ]
            Expect.equal (toolOf plain PipelineTool.Name).Definition PipelineTool.definition "plain"
            let asserting = registered [ PipelineCard.binding None true ]

            Expect.equal
                (toolOf asserting PipelineTool.Name).Definition
                PipelineTool.definitionWithAssertions
                "asserting"
        }

        test "it answers exactly as the shipped tool does" {
            let profile = registered [ PipelineCard.binding None false ]
            let tool = PipelineTool.specToolUnder None

            for pipeline in [ perSubject; ranked; [ Filter(Binary(Gt, Col "nope", Lit(Decimal "1"))) ] ] do
                let w = world ()
                let args = revenueArgs pipeline

                let expected =
                    SpecTool.answerText tool w.Deps w.Scope "u" args |> Async.RunSynchronously

                let w2 = world ()
                Expect.equal (answerText w2 profile PipelineTool.Name args) expected "the same text"
        }

        test "under a profile, the profile's fragment is the card's grammar in the method profile" {
            let pipeline =
                match PipelineProfile.register PipelineProfile.defaultProfile with
                | Ok r -> r
                | Error refusals -> failtestf "%A" refusals

            let profile = registered [ PipelineCard.binding (Some pipeline) false ]
            Expect.stringContains profile.Fragment pipeline.Fragment "folded into the entry"

            Expect.isTrue
                ((registered [ PipelineCard.binding None false ]).Fragment.Contains "pipeline profile"
                 |> not)
                "none without one"
        }
    ]

// ─── 7. Measurement ─────────────────────────────────────────────────

/// Scripted analysis turns: a question, the tool the script calls and its
/// arguments. A scripted turn does not read the prompt, so these grade the
/// registry's own answers to a fixed script — what an applicable choice, a
/// valid first call and a read the card prescribes look like to it — and say
/// nothing about a model, whose benchmark is the per-method evaluation's.
let private turns: (string * string * string) list = [
    "typical daily revenue per site", "subject_mean", meanArgs "\"metric\":\"revenue\""
    "mean revenue in thousands", "subject_mean", meanArgs "\"metric\":\"revenue\",\"scale\":\"thousands\""
    "mean margin per site", "subject_mean", meanArgs "\"metric\":\"margin\""
    "a stable weekly mean", "subject_mean", meanArgs "\"metric\":\"revenue\",\"minRows\":7"
    "total revenue per site", PipelineTool.Name, revenueArgs perSubject
    "the best site", PipelineTool.Name, revenueArgs ranked
    "clusters of sites", "cluster_sites", meanArgs ""
    "how to read a mean", MethodProfile.DescribeName, """{"method":"test.subject_mean"}"""
]

let private measurementTests =
    testList "measurement" [
        test "measurement: fragment size per card, and choose, call and read accuracy over the scripted turns" {
            let profile = registered [ meanBinding (); PipelineCard.binding None false ]

            let sizes = MethodProfile.entryTokens profile
            Expect.equal (sizes |> List.map fst) [ MeanId; PipelineTool.OperationId ] "one entry per card"

            Expect.isTrue
                (sizes |> List.forall (fun (_, t) -> t > 0 && t < 400))
                $"%A{sizes}, %d{profile.FragmentTokens} in all"

            let w = meanWorld ()
            let callable = profile.Tools |> List.map _.Definition.Name |> Set.ofList

            let graded =
                turns
                |> List.map (fun (question, tool, args) ->
                    let chosen = callable.Contains tool

                    let answer = if chosen then answerText w profile tool args else ""

                    let valid = chosen && not (answer.Contains "refused the request")

                    let read =
                        valid
                        && (tool = PipelineTool.Name
                            || answer.Contains "interpretation"
                            || answer.Contains "examples")

                    question, chosen, valid, read)

            let count f = graded |> List.filter f |> List.length
            let choose = count (fun (_, c, _, _) -> c)
            let call = count (fun (_, _, v, _) -> v)
            let read = count (fun (_, _, _, r) -> r)

            Expect.equal (choose, call, read) (7, 5, 5) "choose 7/8, call 5/8, read 5/8 on the script"

            Expect.equal
                (graded
                 |> List.filter (fun (_, c, v, _) -> c && not v)
                 |> List.map (fun (q, _, _, _) -> q))
                [ "mean margin per site"; "a stable weekly mean" ]
                "refused by name: a metric outside the slice, too few rows"
        }
    ]

// ─── 8. The card is the specification's ─────────────────────────────

/// A view as registration checked it, for its card.
let private sampleView: RegisteredView = {
    Module = "trade"
    Definition = {
        Id = "net_by_site"
        Version = "1.0.0"
        Description = "Revenue less margin per site and day."
        Table = "daily-trade"
        Parameters = [
            {
                Name = "min"
                Type = "decimal"
                Description = "The least revenue a row keeps."
                Required = true
            }
            {
                Name = "top"
                Type = "integer"
                Description = "How many rows to keep."
                Required = false
            }
        ]
        Columns = [
            {
                Name = "net"
                Description = "Revenue less margin."
            }
        ]
        Pipeline = "[]"
    }
    Pipeline = []
    PipelineHash = String.replicate 64 "a"
    ModelHash = "sha256:" + String.replicate 64 "b"
    Joins = []
}

/// The hash a generated tool definition cites its card by.
let private hashCitedBy (what: string) (toolDefinition: Result<JVal, 'e>) : string =
    match toolDefinition with
    | Ok(JObj members) ->
        match members |> List.tryFind (fun (k, _) -> k = "card") with
        | Some(_, JObj reference) ->
            match reference |> List.tryFind (fun (k, _) -> k = "hash") with
            | Some(_, JStr hash) -> hash
            | other -> failtestf "%s: the card reference carries no hash: %A" what other
        | other -> failtestf "%s cites no card: %A" what other
    | other -> failtestf "%s did not read: %A" what other

let private citedHash (card: Card) : string =
    hashCitedBy "the tool definition" (ToolDefinition.generate card)

let private specificationTests =
    testList "the card is the specification's" [
        test
            "every card forge builds round-trips through CardCodec, and its CardHash is the one its tool definition cites" {
            for name, card in
                [
                    "the mean card", meanCard
                    "the pipeline card", PipelineCard.cardOf PipelineTool.definition
                    "the asserting pipeline card", PipelineCard.cardOf PipelineTool.definitionWithAssertions
                    "a view's card", ViewRegistry.card sampleView
                ] do
                let text = CardCodec.write card

                match CardCodec.read text with
                | Ok back -> Expect.equal back card $"{name}: the codec gives back the value it wrote"
                | Error faults -> failtestf "%s does not read back: %A" name faults

                let hash =
                    match CardHash.ofCard card with
                    | Ok hash -> hash
                    | Error faults -> failtestf "%s breaks the specification: %A" name faults

                Expect.equal
                    (CardHash.ofText text |> Result.map snd)
                    (Ok hash)
                    $"{name}: its text names the card the value does"

                Expect.equal (citedHash card) hash $"{name}: the tool definition cites the card by its hash"
        }

        test "a view's tool publishes the schema its declared parameter types gave before" {
            let profile = registered (ViewRegistry.bindings [ sampleView ])
            let d = (toolOf profile "view_net_by_site").Definition

            Expect.equal
                (d.Parameters |> List.skip SpecTool.sliceParameters.Length)
                [
                    ToolSchema.parameter "min" "The least revenue a row keeps." true ToolSchema.number
                    ToolSchema.parameter "top" "How many rows to keep." false ToolSchema.integer
                ]
                "a decimal is a number, an integer an integer, each described by its meaning"

            Expect.equal
                (ViewRegistry.card sampleView).Identity.DefinitionHash
                ("sha256:" + sampleView.PipelineHash)
                "the view binds its pipeline's hash, as a content address"
        }

        test "a view's tool text reads its description once, then what it answers" {
            let profile = registered (ViewRegistry.bindings [ sampleView ])
            let d = (toolOf profile "view_net_by_site").Definition
            let description = sampleView.Definition.Description
            let first = d.Description.IndexOf description

            Expect.isGreaterThanOrEqual first 0 "the view's description is the meaning"

            Expect.equal
                (d.Description.IndexOf(description, first + description.Length))
                -1
                "and it is read once, not again as what the view answers"

            Expect.stringContains
                d.Description
                "It answers: the columns 'net', over fact table 'daily-trade'."
                "what it answers names the view's columns and its table"
        }
    ]

// ─── 9. A card registers from its wire text ─────────────────────────

let private corpusRoot =
    IO.Path.Combine(AppContext.BaseDirectory, "fixtures", "method-cards")

let private corpusCards = [ "kmeans"; "weighted-mean"; "linear-trend" ]

let private corpusPath (dir: string) (name: string) = IO.Path.Combine(corpusRoot, dir, name)

let private corpusText (dir: string) =
    IO.File.ReadAllText(corpusPath dir "card.json")

/// The hash the corpus's own generated tool definition cites its card by:
/// the citation a deployment copies, read without the package's hash.
let private corpusHash (dir: string) : string =
    hashCitedBy $"%s{dir}/tool.json" (Wire.read (IO.File.ReadAllText(corpusPath dir "tool.json")))

/// Binds a card to an evaluator implementing its definition that evaluates
/// nothing: what is pinned here is the intake, not the method.
let private stubBound (card: Card) : MethodBinding =
    MethodTool.bind card {
        DefinitionHash = card.Identity.DefinitionHash
        Checks = Map.empty
        Asserts = []
        Evaluate = fun _ _ -> async { return Error "Undocumented" }
    }

let private cardText (source: MethodCardSource) (hash: string) : MethodCardText = {
    Source = source
    Hash = hash
    Bind = stubBound
}

let private corpusFile (dir: string) : MethodCardText =
    cardText (MethodCardSource.File(corpusPath dir "card.json")) (corpusHash dir)

let private intakeRefusalsOf (bindings: MethodBinding list) (texts: MethodCardText list) : MethodIntakeRefusal list =
    match MethodRegistry.registerWithTexts bindings texts with
    | Ok _ -> failtest "expected the registration to be refused"
    | Error refusals -> refusals

let private fromTexts (bindings: MethodBinding list) (texts: MethodCardText list) : MethodProfile =
    match MethodRegistry.registerWithTexts bindings texts with
    | Ok profile -> profile
    | Error refusals -> failtestf "registration refused: %A" (refusals |> List.map MethodIntakeRefusal.describe)

/// An assembly holding the given manifest resources, as a producer's
/// package would.
type private ResourceAssembly(resources: Map<string, string>) =
    inherit Reflection.Assembly()

    override _.GetManifestResourceStream(name: string) : IO.Stream =
        match resources.TryFind name with
        | Some text -> new IO.MemoryStream(Text.Encoding.UTF8.GetBytes text) :> IO.Stream
        | None -> null

    override _.GetName(_: bool) =
        Reflection.AssemblyName "Example.Clustering"

/// One byte of the kmeans card's text changed, in its summary: still a
/// well-formed card, so only its hash tells it apart.
let private tampered () =
    let text = corpusText "kmeans"
    let at = text.IndexOf "Partitions"
    Expect.isGreaterThan at 0 "the summary is where the fixture has it"
    text.Substring(0, at) + "Partitiona" + text.Substring(at + "Partitions".Length)

let private intakeTests =
    testList "a card registers from its wire text" [
        test "the three corpus cards register from their files and are tools and profile entries" {
            let profile = fromTexts [] (corpusCards |> List.map corpusFile)

            let cards = corpusCards |> List.map (fun dir -> CardCodec.read (corpusText dir))

            let toolNames =
                cards
                |> List.map (fun r ->
                    match r with
                    | Ok card -> card.Signature.ToolName
                    | Error faults -> failtestf "a corpus card does not read: %A" faults)

            Expect.equal
                (profile.Tools |> List.map _.Definition.Name)
                (toolNames @ [ MethodProfile.DescribeName ])
                "one tool per card, then describe_method"

            let w = meanWorld ()

            for dir, tool in List.zip corpusCards toolNames do
                Expect.equal
                    (profile.Methods |> List.map _.Card.Identity.Id |> List.contains dir)
                    true
                    $"{dir} is a registered method"

                Expect.stringContains profile.Fragment tool $"{dir} has its entry in the fragment"

                let page =
                    answerText w profile MethodProfile.DescribeName $"""{{"method":"%s{dir}"}}"""

                Expect.isFalse (page.Contains "refused the request") $"describe_method answers for {dir}: {page}"

                let answer = answerText w profile tool (meanArgs "")

                Expect.stringContains
                    answer
                    $"{tool} refused the request"
                    $"{tool} is callable, and its card's validator answers a call naming no roles: {answer}"

                Expect.stringContains answer $"method '%s{dir}'" $"{tool} answers under its card"
        }

        test "a card read from text takes the same door as the card built in code" {
            for dir in corpusCards do
                let card =
                    match CardCodec.read (corpusText dir) with
                    | Ok card -> card
                    | Error faults -> failtestf "%s does not read: %A" dir faults

                let inCode = registered [ stubBound card ]
                let fromText = fromTexts [] [ corpusFile dir ]

                Expect.equal fromText.Fragment inCode.Fragment $"{dir}: the same fragment"

                Expect.equal
                    (fromText.Methods
                     |> List.map (fun m -> m.Card, m.ToolDefinition, m.PromptFragment))
                    (inCode.Methods |> List.map (fun m -> m.Card, m.ToolDefinition, m.PromptFragment))
                    $"{dir}: the same card, tool definition and prompt fragment"

                Expect.equal
                    (fromText.Tools |> List.map _.Definition)
                    (inCode.Tools |> List.map _.Definition)
                    $"{dir}: the same declarations"
        }

        test "a file, an embedded resource and a string are one card, whatever the text's layout" {
            let hash = corpusHash "kmeans"
            let pretty = corpusText "kmeans"

            let canonical =
                match CardCodec.read pretty with
                | Ok card -> CardCodec.write card
                | Error faults -> failtestf "kmeans does not read: %A" faults

            let package =
                ResourceAssembly(Map.ofList [ "Example.Clustering.cards.kmeans.json", canonical ])

            let fragments =
                [
                    MethodCardSource.File(corpusPath "kmeans" "card.json")
                    MethodCardSource.Resource(package, "Example.Clustering.cards.kmeans.json")
                    MethodCardSource.Text pretty
                    MethodCardSource.Text canonical
                ]
                |> List.map (fun source -> (fromTexts [] [ cardText source hash ]).Fragment)

            Expect.equal (List.distinct fragments).Length 1 "every source registers the one card"
        }

        test "a source that cannot be read is refused by name, naming where it is" {
            let package = ResourceAssembly Map.empty

            let refusals =
                intakeRefusalsOf [] [
                    cardText
                        (MethodCardSource.Resource(package, "Example.Clustering.cards.absent.json"))
                        (corpusHash "kmeans")
                    cardText (MethodCardSource.File(corpusPath "kmeans" "absent.json")) (corpusHash "kmeans")
                ]

            Expect.equal (refusals |> List.map MethodIntakeRefusal.name) [ "Unreadable"; "Unreadable" ] "both, together"

            Expect.stringContains
                (MethodIntakeRefusal.describe refusals.Head)
                "Example.Clustering has no resource named 'Example.Clustering.cards.absent.json'"
                "the resource by its name"
        }

        test "a tampered byte is refused by the hash it no longer has" {
            let cited = corpusHash "kmeans"

            let refusals =
                intakeRefusalsOf [] [ cardText (MethodCardSource.Text(tampered ())) cited ]

            match refusals with
            | [ MethodIntakeRefusal.HashMismatch(_, c, hash) as refusal ] ->
                Expect.equal c cited "the citation"
                Expect.notEqual hash cited "the card the text now is"
                Expect.equal (MethodIntakeRefusal.name refusal) "HashMismatch" "by name"
            | other -> failtestf "expected one HashMismatch, got %A" other
        }

        test "a text breaking a rule is refused by the specification's name, and an unreadable one as Malformed" {
            let text = corpusText "weighted-mean"

            let broken =
                text.Replace("\"toolName\": \"weighted_mean\"", "\"toolName\": \"Weighted-Mean\"")

            Expect.notEqual broken text "the tool name is where the fixture has it"

            let malformed = text.Replace("\"meaning\": {", "\"meanings\": {")
            Expect.notEqual malformed text "the meaning is where the fixture has it"

            let refusals =
                intakeRefusalsOf [] [
                    cardText (MethodCardSource.Text broken) (corpusHash "weighted-mean")
                    cardText (MethodCardSource.Text malformed) (corpusHash "weighted-mean")
                ]

            let names = refusals |> List.map MethodIntakeRefusal.name |> List.distinct
            Expect.equal names [ "CardInvalid"; "Malformed" ] "each by the specification's own name"

            match refusals.Head with
            | MethodIntakeRefusal.Specification(_, r) ->
                Expect.stringContains r.At "toolName" "at the path of the rule it breaks"
            | other -> failtestf "expected the rule's refusal first, got %A" other
        }

        test "intake refusals come back beside forge's registration refusals, and nothing registers" {
            let refusals =
                intakeRefusalsOf [ meanBinding (); meanBinding () ] [
                    cardText (MethodCardSource.Text(tampered ())) (corpusHash "kmeans")
                    corpusFile "weighted-mean"
                    {
                        corpusFile "linear-trend" with
                            Bind =
                                fun card ->
                                    MethodTool.bind card {
                                        DefinitionHash = "sha256:" + String.replicate 64 "0"
                                        Checks = Map.empty
                                        Asserts = []
                                        Evaluate = fun _ _ -> async { return Error "Undocumented" }
                                    }
                    }
                ]

            Expect.equal
                (refusals |> List.map MethodIntakeRefusal.name)
                [ "HashMismatch"; "DuplicateId"; "DuplicateToolName"; "DefinitionHashUnbound" ]
                "the text's, then the registration's, all together"
        }
    ]

// ─── The refusal contract's samples ─────────────────────────────────

/// One `MethodRefusal` per case, for the `ISpecRefusal` contract pack.
let methodRefusals: ISpecRefusal list = [
    MethodRefusal.Door(SpecDoorRefusal.NoFacts "daily-trade")
    MethodRefusal.MissingArgument(MeanId, "metric")
    MethodRefusal.ArgumentMistyped(MeanId, "minRows", "an integer")
    MethodRefusal.ArgumentNotAdmitted(MeanId, "scale", [ "unit"; "thousands" ])
    MethodRefusal.Unmet(MeanId, metricInSlice)
    MethodRefusal.Undeclared(MeanId, "Mystery")
    MethodRefusal.Specification(
        MeanId,
        {
            Name = "ArgumentOutOfRange"
            Remedy = "'minRows' admits 1 to 10"
            At = "call.minRows"
        }
    )
]

let tests =
    testList "Method registry" [
        profileTests
        registrationTests
        callTests
        factTests
        describeTests
        pipelineTests
        measurementTests
        specificationTests
        intakeTests
    ]