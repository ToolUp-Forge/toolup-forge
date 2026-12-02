// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

namespace ToolUp.Facts

open System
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
// (`SpecTool`). What is generated from the card, so nothing is written twice:
//
//   - the tool's name is the card's tool name, its description the card's
//     meaning paragraph, and its parameters the door's slice arguments
//     followed by the card's own, each declared from its typed parameter
//     (with its default and admissible range in its description), then
//     `roles` where the card declares a data contract;
//   - the validator refuses a call that omits a required argument, writes one
//     of the wrong type, outside its closed set or outside its bounds, sets a
//     judged argument without its evidence, or fails a precondition the
//     evaluator checks before any read, each by name, the precondition by the
//     card's own name with the card's remedy;
//   - the result is the evaluator's table, which the door bounds and, where
//     it declares rows, asserts as facts whose method is the card's identity:
//     `Computed(card id, card version, parameter hash)`, the parameter hash
//     taken over the card's definition hash and the call's arguments;
//   - the text the model reads names the method, the evaluator's summary, the
//     card's diagnostics with their healthy ranges and its interpretation
//     rules, and never a figure: the figures are the result's.
//
// A card is bound to what runs it in one of two ways: an evaluator a
// component supplies (`MethodTool.bind`), which is how a card read from a
// package or built in code is registered, or an existing spec tool
// (`MethodTool.ofSpecTool`), which keeps its own decoding, validation and
// evaluation and takes its declaration from the card. Either way the binding
// is checked when it is registered (`MethodRegistry.register`).

/// A call of a method, as its evaluator reads it.
type MethodCall = {
    /// The method called.
    Method: Identity
    /// The slice the method is evaluated over.
    Slice: FactSliceQuery
    /// The method's own arguments, by name: those the call wrote and the
    /// defaults of those it omitted, and `roles` where the card declares a
    /// data contract.
    Arguments: Map<string, JsonElement>
    /// The hash over the card's definition hash and the arguments: the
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
        build: unit -> MethodToolBuild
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
    member internal _.Build = build

/// Building a card's tool.
[<RequireQualifiedAccess>]
module MethodTool =

    // ── The signature's schemas ───────────────────────────────────

    /// The argument a card's data contract is written under: one member per
    /// declared role, each naming a column or a list of columns.
    [<Literal>]
    let internal RolesArgument = "roles"

    /// A parameter's tool schema, from its type.
    let schemaOf (parameter: Parameter) : ToolSchemaNode =
        match parameter.Type with
        | ParameterType.Integer _ -> SchemaInteger
        | ParameterType.Number _ -> SchemaNumber
        | ParameterType.Boolean -> SchemaBoolean
        | ParameterType.String admissible -> SchemaString admissible

    let private invariant (f: float) =
        f.ToString("R", Globalization.CultureInfo.InvariantCulture)

    let private bounds (lo: string option) (hi: string option) : string option =
        match lo, hi with
        | Some lo, Some hi -> Some(sprintf "%s to %s" lo hi)
        | Some lo, None -> Some(sprintf "at least %s" lo)
        | None, Some hi -> Some(sprintf "at most %s" hi)
        | None, None -> None

    /// A parameter's admissible range, as the model reads it: its bounds.
    /// A closed set of strings is the schema's enum, not a range.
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

    /// The data contract's schema, when the card declares one: an object with
    /// one member per role, a list of column names where the role binds many.
    let private rolesSchemaOf (card: Card) : ToolSchemaNode option =
        match card.Signature.Roles with
        | [] -> None
        | roles ->
            roles
            |> List.map (fun r ->
                let levels =
                    match r.Levels with
                    | [] -> ""
                    | levels ->
                        " Admitted levels: "
                        + (levels |> List.map CardCodec.levelName |> String.concat ", ")
                        + "."

                ToolSchema.field
                    (CardCodec.roleName r.Role)
                    (r.Meaning + levels)
                    r.Required
                    (if r.Many then
                         ToolSchema.arrayOf ToolSchema.text
                     else
                         ToolSchema.text))
            |> ToolSchema.objectOf
            |> Some

    // ── The declaration ───────────────────────────────────────────

    /// The description a parameter is declared with: its meaning, then its
    /// admissible range and its default where the card gives them.
    let parameterText (parameter: Parameter) : string =
        String.concat "" [
            parameter.Meaning
            match rangeOf parameter with
            | Some range -> sprintf " Admissible: %s." range
            | None -> ()
            match parameter.Default with
            | Some d -> sprintf " Default: %s." (defaultText d)
            | None -> ()
        ]

    /// The card's own declared parameters: one per argument, then `roles`
    /// where the card declares a data contract.
    let private parametersOf (card: Card) : ToolParameterSchema list = [
        for p in card.Signature.Parameters do
            {
                ToolSchema.parameter p.Name (parameterText p) p.Required (schemaOf p) with
                    Default = p.Default |> Option.map defaultText
            }
        match rolesSchemaOf card with
        | Some node ->
            ToolSchema.parameter
                RolesArgument
                "The data contract: the columns that play each role."
                (card.Signature.Roles |> List.exists _.Required)
                node
        | None -> ()
    ]

    /// The effects a card's tool declares: the read, and the write when its
    /// evaluator asserts facts.
    let effectsOf (asserts: string list) : ToolEffectDeclaration =
        if asserts.IsEmpty then
            ToolEffectDeclaration.readFacts
        else
            ToolEffectDeclaration.declare [ ReadFacts; ComputeFacts; WriteState FactEvents.SourceModule ]

    /// The declaration generated from a card: server-resident, on both
    /// surfaces, under the fact store's source.
    let definitionOf (card: Card) (effects: ToolEffectDeclaration) : AIToolDefinition = {
        Name = card.Signature.ToolName
        Description = card.Meaning.Summary
        Parameters = SpecTool.sliceParameters @ parametersOf card
        SourceModule = FactEvents.SourceModule
        EmitsActions = None
        Location = ServerResident
        Surface = Both
        IsLiveInterface = false
        ResultBudget = DefaultResultBudget
        Effects = effects
    }

    // ── The arguments ─────────────────────────────────────────────

    let rec private fits (node: ToolSchemaNode) (v: JsonElement) : bool =
        match node with
        | SchemaString [] -> v.ValueKind = JsonValueKind.String
        | SchemaString values -> v.ValueKind = JsonValueKind.String && List.contains (v.GetString()) values
        | SchemaNumber -> v.ValueKind = JsonValueKind.Number
        | SchemaInteger -> v.ValueKind = JsonValueKind.Number && (let ok, _ = v.TryGetInt64() in ok)
        | SchemaBoolean -> v.ValueKind = JsonValueKind.True || v.ValueKind = JsonValueKind.False
        | SchemaArray items ->
            v.ValueKind = JsonValueKind.Array
            && v.EnumerateArray() |> Seq.forall (fits items)
        | SchemaObject members ->
            v.ValueKind = JsonValueKind.Object
            && members
               |> List.forall (fun m ->
                   match v.TryGetProperty m.MemberName with
                   | true, x -> fits m.MemberSchema x
                   | false, _ -> not m.MemberRequired)

    let private expected (node: ToolSchemaNode) : string =
        match node with
        | SchemaString _ -> "a string"
        | SchemaNumber -> "a number"
        | SchemaInteger -> "an integer"
        | SchemaBoolean -> "true or false"
        | SchemaArray _ -> "an array, each element of its declared shape"
        | SchemaObject _ -> "an object of its declared members"

    /// The refusal an argument earns against its schema, if any.
    let internal argumentRefusal
        (methodId: string)
        (name: string)
        (node: ToolSchemaNode)
        (v: JsonElement)
        : MethodRefusal option =
        match node with
        | SchemaString values when
            not values.IsEmpty
            && v.ValueKind = JsonValueKind.String
            && not (List.contains (v.GetString()) values)
            ->
            Some(MethodRefusal.ArgumentNotAdmitted(methodId, name, values))
        | _ when not (fits node v) -> Some(MethodRefusal.ArgumentMistyped(methodId, name, expected node))
        | _ -> None

    let rec private canonical (sb: StringBuilder) (v: JsonElement) : unit =
        match v.ValueKind with
        | JsonValueKind.Object ->
            sb.Append '{' |> ignore

            v.EnumerateObject()
            |> Seq.sortWith (fun a b -> String.CompareOrdinal(a.Name, b.Name))
            |> Seq.iteri (fun i m ->
                if i > 0 then
                    sb.Append ',' |> ignore

                sb.Append(JsonSerializer.Serialize m.Name).Append(':') |> ignore
                canonical sb m.Value)

            sb.Append '}' |> ignore
        | JsonValueKind.Array ->
            sb.Append '[' |> ignore

            v.EnumerateArray()
            |> Seq.iteri (fun i x ->
                if i > 0 then
                    sb.Append ',' |> ignore

                canonical sb x)

            sb.Append ']' |> ignore
        | JsonValueKind.String -> sb.Append(JsonSerializer.Serialize(v.GetString())) |> ignore
        | _ -> sb.Append(v.GetRawText()) |> ignore

    /// The parameter hash of a call: SHA-256 over the definition hash and the
    /// arguments as canonical JSON (members ordered by name), lower-case hex.
    let parameterHash (definitionHash: string) (arguments: Map<string, JsonElement>) : string =
        let sb = StringBuilder()
        sb.Append(definitionHash).Append('\n').Append('{') |> ignore

        arguments
        |> Map.toList
        |> List.iteri (fun i (name, v) ->
            if i > 0 then
                sb.Append ',' |> ignore

            sb.Append(JsonSerializer.Serialize name).Append(':') |> ignore
            canonical sb v)

        sb.Append '}' |> ignore

        SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()))
        |> Convert.ToHexString
        |> _.ToLowerInvariant()

    let private defaultOf (value: DefaultValue) : JsonElement =
        use document = JsonDocument.Parse(defaultText value)
        document.RootElement.Clone()

    /// The refusal an argument of its parameter's type earns outside the
    /// bounds the parameter declares, named as the specification names it.
    let internal rangeRefusal (methodId: string) (parameter: Parameter) (v: JsonElement) : MethodRefusal option =
        let outside (lo: float option) (hi: float option) (x: float) =
            (lo |> Option.exists (fun lo -> x < lo))
            || (hi |> Option.exists (fun hi -> x > hi))

        let refused =
            v.ValueKind = JsonValueKind.Number
            && match parameter.Type with
               | ParameterType.Integer(lo, hi) ->
                   match v.TryGetInt64() with
                   | true, i -> outside (lo |> Option.map float) (hi |> Option.map float) (float i)
                   | false, _ -> false
               | ParameterType.Number(lo, hi) -> outside lo hi (v.GetDouble())
               | ParameterType.Boolean
               | ParameterType.String _ -> false

        if refused then
            let refusal: Refusal = {
                Name = "ArgumentOutOfRange"
                Remedy = sprintf "'%s' admits %s" parameter.Name (rangeOf parameter |> Option.defaultValue "any value")
                At = "call." + parameter.Name
            }

            Some(MethodRefusal.Specification(methodId, refusal))
        else
            None

    /// The condition a judgement card refuses a call by when it sets the
    /// judged argument without the evidence the card names, if it does.
    let internal judgementUnmet (card: Card) (given: string -> bool) : Condition option =
        match card.Applicability.Choice with
        | Choice.Judgement(parameter, evidence, condition) when given parameter && not (given evidence) ->
            Some condition
        | Choice.Judgement _
        | Choice.Mechanical -> None

    // ── The tool over an evaluator ────────────────────────────────

    /// The text the model reads for a method's result: the method, the
    /// evaluator's summary, the card's diagnostics with their healthy ranges
    /// and its reading rules. Never a figure.
    let summaryOf (card: Card) (evaluation: MethodEvaluation) : string =
        FactTool.serialize {|
            ``method`` = {|
                id = card.Identity.Id
                version = card.Identity.Version
                definitionHash = card.Identity.DefinitionHash
            |}
            summary = evaluation.Summary
            outputs = card.Outputs.Tables |> List.map _.Name
            diagnostics =
                card.Outputs.Diagnostics
                |> List.map (fun d -> {| name = d.Name; healthy = d.Healthy |})
            interpretation = {|
                rules = card.Interpretation.Rules
                say = card.Interpretation.Say
                neverSay = card.Interpretation.NeverSay
            |}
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

    /// The spec tool a card becomes over an evaluator.
    let internal specToolOf
        (card: Card)
        (evaluator: MethodEvaluator)
        : SpecTool<MethodCall, MethodRefusal, MethodEvaluation> =
        let methodId = card.Identity.Id
        let parameters = card.Signature.Parameters

        let roles =
            rolesSchemaOf card
            |> Option.map (fun node -> node, card.Signature.Roles |> List.exists _.Required)

        let decode (root: JsonElement) : Result<SpecRequest<MethodCall>, MethodRefusal> =
            let given (name: string) =
                match root.TryGetProperty name with
                | true, v -> v.ValueKind <> JsonValueKind.Null
                | false, _ -> false

            match SpecTool.sliceOf root with
            | Error door -> Error(MethodRefusal.Door door)
            | Ok slice ->
                match judgementUnmet card given with
                | Some condition -> Error(MethodRefusal.Unmet(methodId, condition))
                | None ->
                    let arguments =
                        [
                            for p in parameters do
                                if given p.Name then
                                    p.Name, (root.GetProperty p.Name).Clone()
                                else
                                    match p.Default with
                                    | Some d -> p.Name, defaultOf d
                                    | None -> ()
                            if roles.IsSome && given RolesArgument then
                                RolesArgument, (root.GetProperty RolesArgument).Clone()
                        ]
                        |> Map.ofList

                    Ok {
                        Slice = slice
                        Spec = {
                            Method = card.Identity
                            Slice = slice
                            Arguments = arguments
                            ParameterHash = parameterHash card.Identity.DefinitionHash arguments
                        }
                    }

        let validate (_: ResolvedScope) (_: string) (request: SpecRequest<MethodCall>) =
            let call = request.Spec

            let declared = [
                for p in parameters do
                    p.Name, p.Required, schemaOf p, Some p
                match roles with
                | Some(node, required) -> RolesArgument, required, node, None
                | None -> ()
            ]

            let signature = [
                for name, required, node, parameter in declared do
                    match call.Arguments.TryFind name with
                    | None when required -> MethodRefusal.MissingArgument(methodId, name)
                    | None -> ()
                    | Some v ->
                        match argumentRefusal methodId name node v with
                        | Some refusal -> refusal
                        | None ->
                            match parameter |> Option.bind (fun p -> rangeRefusal methodId p v) with
                            | Some refusal -> refusal
                            | None -> ()
            ]

            let unmet =
                if not signature.IsEmpty then
                    []
                else
                    card.Applicability.Preconditions
                    |> List.filter (fun c ->
                        match evaluator.Checks.TryFind c.Name with
                        | Some holds -> not (holds call)
                        | None -> false)
                    |> List.map (fun c -> MethodRefusal.Unmet(methodId, c))

            match signature @ unmet with
            | [] -> Ok call
            | refusals -> Error refusals

        let evaluate (read: SpecRead) (request: SpecRequest<MethodCall>) = async {
            match! evaluator.Evaluate read request.Spec with
            | Ok evaluation -> return Ok evaluation
            | Error name ->
                match conditionsOf card |> List.tryFind (fun c -> c.Name = name) with
                | Some condition -> return Error(MethodRefusal.Unmet(methodId, condition))
                | None -> return Error(MethodRefusal.Undeclared(methodId, name))
        }

        {
            Definition = definitionOf card (effectsOf evaluator.Asserts)
            OperationId = methodId
            Version = card.Identity.Version
            Decode = decode
            Validate = validate
            Evaluate = evaluate
            Hash = _.ParameterHash
            Project = _.Result
            Summary = summaryOf card
            OfDoor = MethodRefusal.Door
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
            fun () -> built (specToolOf card evaluator)
        )

    /// A card bound to an existing spec tool, which keeps its own decoding,
    /// validation, evaluation and effects and takes its name and description
    /// from the card. Its parameters are the card's typed ones, then each the
    /// tool declares that the card does not: an argument the specification
    /// types no shape for (an array or an object, such as a pipeline) keeps
    /// the tool's own declaration. The card's id and version must be the
    /// tool's operation id and version, and `definitionHash` is the definition
    /// the tool implements; `grammar` is the text the tool's spec is read
    /// under, which the card's profile entry carries.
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
            fun () ->
                let generated = definitionOf card tool.Definition.Effects
                let named = generated.Parameters |> List.map _.Name |> Set.ofList

                built {
                    tool with
                        Definition = {
                            generated with
                                Parameters =
                                    generated.Parameters
                                    @ (tool.Definition.Parameters |> List.filter (fun p -> not (named.Contains p.Name)))
                        }
                }
        )