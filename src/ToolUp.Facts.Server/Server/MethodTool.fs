// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

namespace ToolUp.Facts

open System
open System.IO
open System.Security.Cryptography
open System.Text
open System.Text.Json
open Microsoft.AspNetCore.Http
open ToolUp.Platform
open ToolUp.Platform.Scope
open Fuaran.MethodCards

// ─── One tool per method card ────────────────────────────────────────
//
// A method card (`Fuaran.MethodCards.Card`) becomes one spec tool
// (`SpecTool`). The specification's generators write what the model meets,
// so what it is told, what is refused and what is recorded cannot drift
// apart:
//
//   - the declaration is the card's generated tool definition
//     (`ToolDefinition.generate`): its name, its description and each
//     property of its input schema, spliced verbatim after the slice
//     arguments every method takes;
//   - the call is the package's validator's (`Fuaran.MethodCards.Validator.validate`) twice:
//     before any read against a profile that meets every condition the card
//     checks, so the call's own faults come back together; and after the
//     read against the profile of the gated slice, so the data conditions
//     are refused by the card's names. Between the two, the evaluator's
//     checks of the preconditions the card leaves to it;
//   - the parameter hash is the content address of the resolved call
//     (`Fuaran.MethodCards.Validator.paramHash`), and an asserted row's method is the result
//     envelope's Fact projection, `Computed(card id, card version,
//     parameter hash)`;
//   - the text the model reads carries the result envelope
//     (`ResultEnvelope.generate`) over the call, the slice's profile and its
//     vintage, with the card's reading rules. Forge hands it no table and no
//     diagnostic value, so it carries no figure: the figures are the
//     result's, shown to the user, and the asserted facts'.
//
// A card is bound to what runs it in one of two ways: an evaluator a
// component supplies (`MethodTool.bind`), which is how a card read from a
// package or built in code is registered, or an existing spec tool
// (`MethodTool.ofSpecTool`), which keeps its own decoding, validation,
// evaluation and description and takes its name and typed parameters from
// the card. Either way the binding is checked when it is registered
// (`MethodRegistry.register`).

/// A call of a method, as its evaluator reads it.
type MethodCall = {
    /// The method called.
    Method: Identity
    /// The slice the method is evaluated over.
    Slice: FactSliceQuery
    /// The method's own arguments as the validator resolved them, by name:
    /// those the call wrote and the defaults of those it omitted, and `roles`
    /// where the call binds the card's data contract.
    Arguments: Map<string, JsonElement>
    /// The content address of the resolved call (`Fuaran.MethodCards.Validator.paramHash`): the
    /// parameter hash a fact computed by the call names.
    ParameterHash: string
}

/// What a method's evaluation answers.
type MethodEvaluation = {
    /// The result as the door reads it.
    Result: SpecResult
    /// The text the model reads of the result: its shape and what was
    /// withheld, never a figure.
    Summary: string
}

/// What runs a card, supplied by the component that registers it.
type MethodEvaluator = {
    /// The definition hash the evaluator implements. A card whose
    /// definition hash is not this one is refused at registration.
    DefinitionHash: string
    /// The preconditions checked before any fact is read, by the card's
    /// precondition name: whether the call meets it. A precondition on the
    /// data is the evaluation's to refuse.
    Checks: Map<string, MethodCall -> bool>
    /// The registered derived metrics the evaluation asserts facts of. Empty:
    /// the result is a block only, and the tool declares no write. The card
    /// names its outputs; which of them are recorded as facts is the host's.
    Asserts: string list
    /// The evaluation over the gated slice: the result, or the name of the
    /// card condition (a precondition or a declared refusal) it refused under.
    Evaluate: SpecRead -> MethodCall -> Async<Result<MethodEvaluation, string>>
}

/// What a registered method tool answers a call with, over explicit
/// dependencies: the fact browse's, the scope, the principal and the
/// arguments.
type MethodAnswer = FactBrowseHandler.FactBrowseDeps -> ResolvedScope -> string -> string -> Async<string>

/// A method tool as registration built it: its declaration, its answer over
/// explicit dependencies and its executor.
type MethodToolBuild = {
    /// The tool's declaration.
    Definition: AIToolDefinition
    /// The answer over explicit dependencies.
    Answer: MethodAnswer
    /// The registered executor.
    Executor: HttpContext -> string -> Async<string>
}

/// A card bound to what runs it. Built by `MethodTool.bind` or
/// `MethodTool.ofSpecTool`, and checked by `MethodRegistry.register`.
[<Sealed>]
type MethodBinding
    internal
    (
        card: Card,
        definitionHash: string,
        checks: string list,
        asserts: string list,
        operation: (string * string) option,
        grammar: string option,
        build: Fuaran.Core.JVal -> MethodToolBuild
    ) =
    /// The card.
    member _.Card = card
    /// The definition hash the binding implements.
    member _.DefinitionHash = definitionHash
    /// The preconditions the binding checks before any read.
    member _.Checks = checks
    /// The registered derived metrics the binding asserts facts of.
    member _.Asserts = asserts
    /// The operation id and version a bound spec tool asserts under, when
    /// the binding is over one.
    member _.Operation = operation
    /// What the binding adds to the card's profile entry: the grammar an
    /// existing tool reads its spec under.
    member _.Grammar = grammar
    /// The tool over the card's generated tool definition.
    member internal _.Build = build

/// What a card's tool refuses a call with: one refusal, or the data
/// conditions the gated slice breaks, which come back together.
[<RequireQualifiedAccess>]
type internal CardRefusal =
    | One of MethodRefusal
    | Data of MethodRefusal list

    member private this.All =
        match this with
        | CardRefusal.One refusal -> [ refusal :> ISpecRefusal ]
        | CardRefusal.Data refusals -> refusals |> List.map (fun r -> r :> ISpecRefusal)

    interface ISpecRefusal with
        member this.Name = this.All |> List.map _.Name |> String.concat ", "

        member this.Remedy =
            match this.All with
            | [ one ] -> one.Remedy
            | many ->
                many
                |> List.mapi (fun i r -> sprintf "(%d) %s" (i + 1) r.Remedy)
                |> String.concat "; "

        member this.Admissible = this.All |> List.collect _.Admissible

/// A card's call as the door carries it: the arguments as written, and the
/// call the validator resolved them to before the read.
type internal CardCall = {
    Written: Fuaran.Core.JVal
    Resolved: MethodCall option
}

/// A card's evaluation with its result envelope.
type internal CardResult = {
    Evaluation: MethodEvaluation
    Envelope: Fuaran.Core.JVal
}

/// Building a card's tool.
[<RequireQualifiedAccess>]
module MethodTool =

    open Fuaran.Core

    /// The argument a card's data contract is written under: one member per
    /// declared role, each naming a column or a list of columns.
    [<Literal>]
    let internal RolesArgument = "roles"

    let private invariant (f: float) =
        f.ToString("R", Globalization.CultureInfo.InvariantCulture)

    let private bounds (lo: string option) (hi: string option) : string option =
        match lo, hi with
        | Some lo, Some hi -> Some(sprintf "%s to %s" lo hi)
        | Some lo, None -> Some(sprintf "at least %s" lo)
        | None, Some hi -> Some(sprintf "at most %s" hi)
        | None, None -> None

    /// A parameter's admissible range, as `describe_method` names it: its
    /// bounds. A closed set of strings is the schema's enum, not a range.
    let internal rangeOf (parameter: Parameter) : string option =
        match parameter.Type with
        | ParameterType.Integer(lo, hi) -> bounds (lo |> Option.map string) (hi |> Option.map string)
        | ParameterType.Number(lo, hi) -> bounds (lo |> Option.map invariant) (hi |> Option.map invariant)
        | ParameterType.Boolean
        | ParameterType.String _ -> None

    /// A default as JSON text.
    let internal defaultText (value: DefaultValue) : string =
        match value with
        | DefaultValue.Integer i -> string i
        | DefaultValue.Number f -> invariant f
        | DefaultValue.Boolean b -> if b then "true" else "false"
        | DefaultValue.String s -> JsonSerializer.Serialize s

    // ── The generated values ──────────────────────────────────────

    let private memberOf (name: string) (value: JVal) : JVal option =
        match value with
        | JObj members -> members |> List.tryFind (fun (k, _) -> k = name) |> Option.map snd
        | _ -> None

    let private textOf (name: string) (value: JVal) : string =
        match memberOf name value with
        | Some(JStr s) -> s
        | _ -> ""

    /// The canonical text of a value the specification's generators wrote.
    let private canonical (value: JVal) : string =
        match Fuaran.MethodCards.Wire.write value with
        | Ok text -> text
        | Error reason -> failwithf "a generated value has no canonical text: %s" reason

    let private element (value: JVal) : JsonElement =
        use document = JsonDocument.Parse(canonical value)
        document.RootElement.Clone()

    // ── The declaration ───────────────────────────────────────────

    /// The card's own parameters, as its generated input schema declares
    /// them: each property spliced verbatim as a rendered schema, required as
    /// the schema's required list says.
    let private parametersOf (toolDefinition: JVal) : ToolParameterSchema list =
        let schema = memberOf "inputSchema" toolDefinition

        let required =
            match schema |> Option.bind (memberOf "required") with
            | Some(JArr names) ->
                names
                |> List.choose (fun n ->
                    match n with
                    | JStr s -> Some s
                    | _ -> None)
            | _ -> []

        match schema |> Option.bind (memberOf "properties") with
        | Some(JObj properties) ->
            properties
            |> List.map (fun (name, property) -> {
                ToolParameterSchema.Name = name
                Type = canonical property
                Description = textOf "description" property
                Required = List.contains name required
                Default = memberOf "default" property |> Option.map canonical
            })
        | _ -> []

    /// The effects a card's tool declares: the read, and the write when its
    /// evaluator asserts facts.
    let effectsOf (asserts: string list) : ToolEffectDeclaration =
        if asserts.IsEmpty then
            ToolEffectDeclaration.readFacts
        else
            ToolEffectDeclaration.declare [ ReadFacts; ComputeFacts; WriteState FactEvents.SourceModule ]

    /// The declaration a card's generated tool definition
    /// (`ToolDefinition.generate`) gives: its name and description, and the
    /// slice arguments every method takes followed by the schema's
    /// properties. Server-resident, on both surfaces, under the fact store's
    /// source.
    let declarationOf (toolDefinition: JVal) (effects: ToolEffectDeclaration) : AIToolDefinition = {
        Name = textOf "name" toolDefinition
        Description = textOf "description" toolDefinition
        Parameters = SpecTool.sliceParameters @ parametersOf toolDefinition
        SourceModule = FactEvents.SourceModule
        EmitsActions = None
        Location = ServerResident
        Surface = Both
        IsLiveInterface = false
        ResultBudget = DefaultResultBudget
        Effects = effects
    }

    // ── The data profile ──────────────────────────────────────────

    let private sliceArguments =
        SpecTool.sliceParameters |> List.map _.Name |> Set.ofList

    /// The arguments a call wrote for its card: every member but the slice's,
    /// a member written as null being one not written.
    let private writtenOf (root: JsonElement) : Result<JVal, string> =
        use stream = new MemoryStream()

        do
            use writer = new Utf8JsonWriter(stream)
            writer.WriteStartObject()

            for m in root.EnumerateObject() do
                if not (sliceArguments.Contains m.Name) && m.Value.ValueKind <> JsonValueKind.Null then
                    m.WriteTo writer

            writer.WriteEndObject()

        Fuaran.MethodCards.Wire.read (Encoding.UTF8.GetString(stream.ToArray()))

    /// The profile of data that meets every condition a card checks: each
    /// column the call binds, at a level its role admits and never missing,
    /// over more rows than any check asks for. Validated against it, a call
    /// draws only the faults of its own arguments, roles and judgement.
    let private admitting (card: Card) (written: JVal) : DataProfile =
        let bound =
            match memberOf RolesArgument written with
            | Some(JObj roles) -> roles
            | _ -> []

        let columns = [
            for spec in card.Signature.Roles do
                let level = spec.Levels |> List.tryHead |> Option.defaultValue Level.Numeric

                let named =
                    match bound |> List.tryFind (fun (k, _) -> k = CardCodec.roleName spec.Role) with
                    | Some(_, JStr column) -> [ column ]
                    | Some(_, JArr columns) ->
                        columns
                        |> List.choose (fun c ->
                            match c with
                            | JStr column -> Some column
                            | _ -> None)
                    | _ -> []

                for column in named do
                    ({
                        Name = column
                        Level = level
                        MissingPercent = 0
                    }
                    : ColumnProfile)
        ]

        {
            DataProfile.Rows = Int32.MaxValue
            Columns = columns |> List.distinctBy _.Name
        }

    let private levelOf (columnType: ColumnType) : Level =
        match columnType with
        | DecimalType
        | IntType
        | FloatType -> Level.Numeric
        | BoolType -> Level.Binary
        | DateType
        | TimestampType _ -> Level.Ordinal
        | StringType -> Level.Nominal

    /// The profile of a gated slice: its rows, and each of its columns with
    /// its measurement level (a number numeric, a boolean binary, a date or
    /// an instant ordinal, text nominal) and the whole percentage of rows it
    /// holds no value in, rounded up. A withheld cell holds none.
    let profileOf (slice: FactSlice) : Result<DataProfile, string> =
        FactBrowseSlice.decode slice
        |> Result.map (fun table ->
            let rows = Table.rowCount table

            {
                DataProfile.Rows = rows
                Columns =
                    table.Schema
                    |> List.map (fun field ->
                        let missing =
                            Table.tryColumn field.Name table
                            |> Option.map Column.toCells
                            |> Option.defaultValue []
                            |> List.filter (fun c ->
                                match c with
                                | Null -> true
                                | _ -> false)
                            |> List.length

                        ({
                            Name = field.Name
                            Level = levelOf field.Type
                            MissingPercent = if rows = 0 then 0 else (missing * 100 + rows - 1) / rows
                        }
                        : ColumnProfile))
            })

    /// The vintage of a gated slice: the content address of its canonical
    /// text, the data the method read.
    let vintageOf (slice: FactSlice) : string =
        "sha256:"
        + (SHA256.HashData(Encoding.UTF8.GetBytes slice.Table)
           |> Convert.ToHexString
           |> _.ToLowerInvariant())

    // ── The tool over an evaluator ────────────────────────────────

    /// The call an evaluator reads, from the call the validator resolved.
    let private callOf (card: Card) (slice: FactSliceQuery) (resolved: ResolvedCall) : MethodCall =
        let roles =
            match resolved.Roles, memberOf RolesArgument (Validator.encodeResolved card resolved) with
            | [], _
            | _, None -> []
            | _, Some bound -> [ RolesArgument, element bound ]

        {
            Method = card.Identity
            Slice = slice
            Arguments =
                (resolved.Arguments |> List.map (fun (name, v) -> name, element v)) @ roles
                |> Map.ofList
            ParameterHash = Validator.paramHash card resolved
        }

    /// The text the model reads for a method's result: the result envelope,
    /// the evaluator's summary, the card's outputs and its diagnostics with
    /// their healthy ranges. Never a figure.
    let private summaryOf (card: Card) (result: CardResult) : string =
        FactTool.serialize {|
            envelope = element result.Envelope
            summary = result.Evaluation.Summary
            outputs = card.Outputs.Tables |> List.map _.Name
            diagnostics =
                card.Outputs.Diagnostics
                |> List.map (fun d -> {| name = d.Name; healthy = d.Healthy |})
            note =
                "The result's figures are the server's evaluation, shown to the user; present them and state no number that is not an asserted fact."
        |}

    /// Every condition a card names: its preconditions, its evaluator's
    /// refusals and the judgement its choice requires.
    let internal conditionsOf (card: Card) : Condition list =
        card.Applicability.Preconditions
        @ card.Signature.Refusals
        @ (match card.Applicability.Choice with
           | Choice.Judgement(_, _, condition) -> [ condition ]
           | Choice.Mechanical -> [])

    /// The spec tool a card becomes over an evaluator, declared by its
    /// generated tool definition.
    let internal specToolOf
        (card: Card)
        (evaluator: MethodEvaluator)
        (toolDefinition: JVal)
        : SpecTool<CardCall, CardRefusal, CardResult> =
        let methodId = card.Identity.Id

        let refused (refusals: Refusal list) =
            refusals |> List.map (fun r -> MethodRefusal.Specification(methodId, r))

        let decode (root: JsonElement) : Result<SpecRequest<CardCall>, CardRefusal> =
            match SpecTool.sliceOf root with
            | Error door -> Error(CardRefusal.One(MethodRefusal.Door door))
            | Ok slice ->
                match writtenOf root with
                | Error reason -> Error(CardRefusal.One(MethodRefusal.Door(SpecDoorRefusal.MalformedArguments reason)))
                | Ok written ->
                    Ok {
                        Slice = slice
                        Spec = { Written = written; Resolved = None }
                    }

        let validate (_: ResolvedScope) (_: string) (request: SpecRequest<CardCall>) =
            let written = request.Spec.Written

            match Validator.validate card (admitting card written) written with
            | Error refusals -> Error(refused refusals |> List.map CardRefusal.One)
            | Ok resolved ->
                let call = callOf card request.Slice resolved

                let unmet =
                    card.Applicability.Preconditions
                    |> List.filter (fun c ->
                        match evaluator.Checks.TryFind c.Name with
                        | Some holds -> not (holds call)
                        | None -> false)
                    |> List.map (fun c -> CardRefusal.One(MethodRefusal.Unmet(methodId, c)))

                match unmet with
                | [] ->
                    Ok {
                        request.Spec with
                            Resolved = Some call
                    }
                | refusals -> Error refusals

        let evaluate (read: SpecRead) (request: SpecRequest<CardCall>) = async {
            let call =
                request.Spec.Resolved
                |> Option.defaultWith (fun () -> invalidOp "the door evaluates a call only once it is validated")

            match profileOf read.Slice with
            | Error reason -> return Error(CardRefusal.One(MethodRefusal.Door(SpecDoorRefusal.SliceRefused reason)))
            | Ok profile ->
                match Validator.validate card profile request.Spec.Written with
                | Error refusals -> return Error(CardRefusal.Data(refused refusals))
                | Ok _ ->
                    match! evaluator.Evaluate read call with
                    | Error name ->
                        match conditionsOf card |> List.tryFind (fun c -> c.Name = name) with
                        | Some condition -> return Error(CardRefusal.One(MethodRefusal.Unmet(methodId, condition)))
                        | None -> return Error(CardRefusal.One(MethodRefusal.Undeclared(methodId, name)))
                    | Ok evaluation ->
                        let run: Run = {
                            Call = request.Spec.Written
                            Data = profile
                            Vintage = vintageOf read.Slice
                            Tables = []
                            Diagnostics = []
                            Warnings = []
                        }

                        match ResultEnvelope.generate card run with
                        | Error refusals -> return Error(CardRefusal.Data(refused refusals))
                        | Ok envelope ->
                            return
                                Ok {
                                    Evaluation = evaluation
                                    Envelope = envelope
                                }
        }

        {
            Definition = declarationOf toolDefinition (effectsOf evaluator.Asserts)
            OperationId = methodId
            Version = card.Identity.Version
            Decode = decode
            Validate = validate
            Evaluate = evaluate
            Hash = fun c -> c.Resolved |> Option.map _.ParameterHash |> Option.defaultValue ""
            Project = _.Evaluation.Result
            Summary = summaryOf card
            OfDoor = MethodRefusal.Door >> CardRefusal.One
        }

    let private built (tool: SpecTool<'Spec, 'Refusal, 'Result>) : MethodToolBuild = {
        Definition = tool.Definition
        Answer = SpecTool.answerText tool
        Executor = SpecTool.executor tool
    }

    /// A card bound to an evaluator its registering component supplies: a
    /// card read from a package, or one built in code. Checked when it is
    /// registered.
    let bind (card: Card) (evaluator: MethodEvaluator) : MethodBinding =
        MethodBinding(
            card,
            evaluator.DefinitionHash,
            evaluator.Checks |> Map.toList |> List.map fst,
            evaluator.Asserts,
            None,
            None,
            fun toolDefinition -> built (specToolOf card evaluator toolDefinition)
        )

    /// A card bound to an existing spec tool, which keeps its own decoding,
    /// validation, evaluation, effects and description, and takes its name
    /// from the card. Its parameters are the card's generated ones, then each
    /// the tool declares that the card does not: an argument the
    /// specification types no shape for (an array or an object, such as a
    /// pipeline) keeps the tool's own declaration. The card's id and version
    /// must be the tool's operation id and version, and `definitionHash` is
    /// the definition the tool implements; `grammar` is the text the tool's
    /// spec is read under, which the card's profile entry carries.
    let ofSpecTool
        (card: Card)
        (definitionHash: string)
        (grammar: string option)
        (tool: SpecTool<'Spec, 'Refusal, 'Result>)
        : MethodBinding =
        MethodBinding(
            card,
            definitionHash,
            [],
            [],
            Some(tool.OperationId, tool.Version),
            grammar,
            fun toolDefinition ->
                let generated = declarationOf toolDefinition tool.Definition.Effects
                let named = generated.Parameters |> List.map _.Name |> Set.ofList

                built {
                    tool with
                        Definition = {
                            generated with
                                Description = tool.Definition.Description
                                Parameters =
                                    generated.Parameters
                                    @ (tool.Definition.Parameters |> List.filter (fun p -> not (named.Contains p.Name)))
                        }
                }
        )