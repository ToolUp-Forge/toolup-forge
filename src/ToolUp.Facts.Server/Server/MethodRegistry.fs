// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

namespace ToolUp.Facts

open System
open System.IO
open System.Reflection
open Microsoft.FSharp.Reflection
open ToolUp.Platform
open Fuaran.Core
open Fuaran.MethodCards

// ─── The method registry ─────────────────────────────────────────────
//
// A deployment registers method cards (`Fuaran.MethodCards.Card`), each bound
// to what runs it (`MethodTool.bind` over an evaluator, `MethodTool.ofSpecTool`
// over an existing spec tool), and gets the method profile: one tool per card,
// the prompt fragment and `describe_method` (`MethodProfile`). A card built in
// code by another component registers exactly as a card read from a package
// does, under the same refusals. A card a producer ships as canonical wire
// text (a file, an embedded resource, a string) registers through
// `MethodRegistry.registerWithTexts`: the package reads, checks and hashes it
// (`Fuaran.MethodCards.CardHash.ofText`), the hash must be the one the
// deployment cites it by, and it then takes the same door as a card built in
// code. Compose the profile with `FactsComposeOptions.Methods`.
//
// Registration refuses, each by name and all together, and registers
// nothing when it refuses:
//
//   - a card that breaks a rule of the method card specification
//     (`Rules.check`: its id, version, definition hash, tool name, argument
//     and condition names, defaults, bounds, seed, bands and templates), each
//     rule by the path it is refused at, or whose prompt fragment does not
//     fit the default budget;
//   - a card whose id or tool name repeats another card's (or
//     `describe_method`'s), or which has no meaning paragraph;
//   - a parameter that is one of the slice arguments every method takes, or
//     whose default is not of its type;
//   - a card whose definition hash is not the one its binding implements, or
//     (over an existing spec tool) whose id and version are not the tool's
//     operation and version;
//   - a condition named as the door or the method tool already refuse, or
//     whose statement or remedy is empty or more than one line; and a check
//     naming no declared precondition.

/// Why a registration was refused. Nothing was registered.
[<RequireQualifiedAccess>]
type MethodRegistrationRefusal =
    /// Two cards share an id.
    | DuplicateId of methodId: string
    /// A card has no meaning paragraph, which is its tool's description.
    | NoMeaning of methodId: string
    /// A card's tool name is another card's, or `describe_method`.
    | DuplicateToolName of methodId: string * toolName: string
    /// A parameter's name is a slice argument every method takes.
    | ParameterNameReserved of methodId: string * parameter: string
    /// A parameter's default is not of the parameter's type.
    | DefaultDoesNotFit of methodId: string * parameter: string * reason: string
    /// The card's definition hash is not the one its binding implements.
    | DefinitionHashUnbound of methodId: string * cardHash: string * boundHash: string
    /// The card's id and version are not the bound spec tool's operation and
    /// version.
    | IdentityUnbound of methodId: string * version: string * operation: string * operationVersion: string
    /// A condition's name is one the door or the method tool already refuse
    /// with.
    | ConditionNameInvalid of methodId: string * name: string
    /// A condition's statement or remedy is empty or more than one line.
    | ConditionTextInvalid of methodId: string * name: string
    /// The binding checks a precondition the card does not declare.
    | CheckUndeclared of methodId: string * name: string
    /// The card breaks a rule of the method card specification: the
    /// specification's refusal, with the path it names.
    | CardInvalid of methodId: string * refusal: Refusal

/// Reading a `MethodRegistrationRefusal`.
[<RequireQualifiedAccess>]
module MethodRegistrationRefusal =

    /// One sentence naming what to repair.
    let describe (refusal: MethodRegistrationRefusal) : string =
        match refusal with
        | MethodRegistrationRefusal.DuplicateId id -> sprintf "two method cards have the id '%s'" id
        | MethodRegistrationRefusal.NoMeaning id ->
            sprintf "method '%s' has no meaning paragraph, which is its tool's description" id
        | MethodRegistrationRefusal.DuplicateToolName(id, tool) ->
            sprintf "method '%s' names the tool '%s', which another registered tool already has" id tool
        | MethodRegistrationRefusal.ParameterNameReserved(id, parameter) ->
            sprintf "method '%s' declares the parameter '%s', which is a slice argument every method takes" id parameter
        | MethodRegistrationRefusal.DefaultDoesNotFit(id, parameter, reason) ->
            sprintf "method '%s': the default of parameter '%s' does not fit: %s" id parameter reason
        | MethodRegistrationRefusal.DefinitionHashUnbound(id, cardHash, boundHash) ->
            sprintf "method '%s' binds the definition '%s', but its evaluator implements '%s'" id cardHash boundHash
        | MethodRegistrationRefusal.IdentityUnbound(id, version, operation, operationVersion) ->
            sprintf
                "method '%s' v%s is bound to a tool asserting as '%s' v%s; a card over a spec tool is that tool's operation and version"
                id
                version
                operation
                operationVersion
        | MethodRegistrationRefusal.ConditionNameInvalid(id, name) ->
            sprintf
                "method '%s' names a condition '%s', which the method tool already refuses with; name it otherwise"
                id
                name
        | MethodRegistrationRefusal.ConditionTextInvalid(id, name) ->
            sprintf "method '%s': condition '%s' needs a one-line statement and a one-line remedy" id name
        | MethodRegistrationRefusal.CheckUndeclared(id, name) ->
            sprintf
                "method '%s' is bound with a check for '%s', which its card does not declare as a precondition"
                id
                name
        | MethodRegistrationRefusal.CardInvalid(id, refusal) ->
            sprintf "method '%s' breaks the method card specification at %s: %s" id refusal.At refusal.Remedy

/// Where a card's wire text is. A deployment names it; nothing is
/// discovered, and nothing is fetched.
[<RequireQualifiedAccess>]
type MethodCardSource =
    /// A file, read as UTF-8.
    | File of path: string
    /// A manifest resource of an assembly, such as the producer's package's.
    | Resource of assembly: Assembly * name: string
    /// The text itself.
    | Text of text: string

/// Reading a `MethodCardSource`.
[<RequireQualifiedAccess>]
module MethodCardSource =

    /// Where the text is, for a refusal to name.
    let describe (source: MethodCardSource) : string =
        match source with
        | MethodCardSource.File path -> sprintf "the file '%s'" path
        | MethodCardSource.Resource(assembly, name) -> sprintf "the resource '%s' of %s" name (assembly.GetName().Name)
        | MethodCardSource.Text _ -> "a card text"

    /// The text, or why it cannot be read.
    let read (source: MethodCardSource) : Result<string, string> =
        match source with
        | MethodCardSource.Text text -> Ok text
        | MethodCardSource.File path ->
            try
                Ok(File.ReadAllText path)
            with
            | :? IOException
            | :? UnauthorizedAccessException as e -> Error e.Message
        | MethodCardSource.Resource(assembly, name) ->
            match assembly.GetManifestResourceStream name with
            | null -> Error(sprintf "%s has no resource named '%s'" (assembly.GetName().Name) name)
            | stream ->
                use reader = new StreamReader(stream)
                Ok(reader.ReadToEnd())

/// A card given by its wire text: where the text is, the hash the
/// deployment cites it by (the card's content address, `sha256:<64 hex>`,
/// which every artefact generated from it carries), and what runs it.
type MethodCardText = {
    /// Where the text is.
    Source: MethodCardSource
    /// The card's hash, as the deployment cites it.
    Hash: string
    /// The card, once read, bound to what runs it: `MethodTool.bind` over an
    /// evaluator, or `MethodTool.ofSpecTool`.
    Bind: Card -> MethodBinding
}

/// Why a registration from text was refused. Nothing was registered.
[<RequireQualifiedAccess>]
type MethodIntakeRefusal =
    /// The source could not be read.
    | Unreadable of source: MethodCardSource * reason: string
    /// The text is not a well-formed card: the specification's refusal
    /// (`Malformed` or `CardInvalid`), with the path it names.
    | Specification of source: MethodCardSource * refusal: Refusal
    /// The card's hash is not the one the deployment cites it by.
    | HashMismatch of source: MethodCardSource * cited: string * hash: string
    /// A refusal of the registration itself, as `MethodRegistry.register`
    /// gives it.
    | Registration of MethodRegistrationRefusal

/// Reading a `MethodIntakeRefusal`.
[<RequireQualifiedAccess>]
module MethodIntakeRefusal =

    /// The refusal's name: the specification's own for a card it refuses,
    /// forge's otherwise.
    let name (refusal: MethodIntakeRefusal) : string =
        match refusal with
        | MethodIntakeRefusal.Unreadable _ -> "Unreadable"
        | MethodIntakeRefusal.Specification(_, r) -> r.Name
        | MethodIntakeRefusal.HashMismatch _ -> "HashMismatch"
        | MethodIntakeRefusal.Registration r ->
            (FSharpValue.GetUnionFields(r, typeof<MethodRegistrationRefusal>) |> fst).Name

    /// One sentence naming what to repair.
    let describe (refusal: MethodIntakeRefusal) : string =
        match refusal with
        | MethodIntakeRefusal.Unreadable(source, reason) ->
            sprintf "%s cannot be read: %s" (MethodCardSource.describe source) reason
        | MethodIntakeRefusal.Specification(source, r) ->
            sprintf "%s is refused as %s at %s: %s" (MethodCardSource.describe source) r.Name r.At r.Remedy
        | MethodIntakeRefusal.HashMismatch(source, cited, hash) ->
            sprintf
                "%s is the card '%s', not the card '%s' it is cited by; cite the card you mean, or restore its text"
                (MethodCardSource.describe source)
                hash
                cited
        | MethodIntakeRefusal.Registration r -> MethodRegistrationRefusal.describe r

/// Registering method cards.
[<RequireQualifiedAccess>]
module MethodRegistry =

    /// The names a method tool already refuses with: the door's and the
    /// method tool's own. No card condition may take one; the specification's
    /// own refusal names (`Rules.reservedNames`) are refused by its rules.
    let reservedNames: Set<string> =
        set [
            yield! FSharpType.GetUnionCases typeof<SpecDoorRefusal> |> Array.map _.Name
            "MissingArgument"
            "ArgumentMistyped"
            "ArgumentNotAdmitted"
            "UndeclaredRefusal"
        ]

    let private refusedByForgeOnly: Set<string> =
        reservedNames - Set.ofList Rules.reservedNames

    let private sliceArguments: Set<string> =
        SpecTool.sliceParameters |> List.map _.Name |> Set.ofList

    let private oneLine (s: string) : bool =
        not (String.IsNullOrWhiteSpace s) && not (s.Contains '\n' || s.Contains '\r')

    /// The type a default of the given kind is: the parameter's own, or the
    /// sentence naming what it is not.
    let private defaultFits (p: Parameter) : string option =
        match p.Type, p.Default with
        | _, None
        | ParameterType.Integer _, Some(DefaultValue.Integer _)
        | ParameterType.Number _, Some(DefaultValue.Number _)
        | ParameterType.Boolean, Some(DefaultValue.Boolean _)
        | ParameterType.String _, Some(DefaultValue.String _) -> None
        | t, Some _ -> Some(sprintf "it is not a %s" (CardCodec.typeName t))

    /// The artefacts the specification generates from a card at
    /// registration: its tool definition and its prompt-fragment entry, or
    /// every refusal met generating them.
    let private generated (card: Card) : Result<JVal * JVal, Refusal list> =
        match ToolDefinition.generate card, PromptFragment.generate card with
        | Ok tool, Ok fragment -> Ok(tool, fragment)
        | tool, fragment ->
            let faults r =
                match r with
                | Error refusals -> refusals
                | Ok _ -> []

            Error(faults tool @ faults fragment)

    /// One binding's refusals.
    let private check (binding: MethodBinding) : MethodRegistrationRefusal list =
        let card = binding.Card
        let id = card.Identity.Id
        let conditions = MethodTool.conditionsOf card

        let preconditions =
            card.Applicability.Preconditions |> List.map _.Name |> Set.ofList

        [
            if String.IsNullOrWhiteSpace card.Meaning.Summary then
                MethodRegistrationRefusal.NoMeaning id
            for p in card.Signature.Parameters do
                if sliceArguments.Contains p.Name then
                    MethodRegistrationRefusal.ParameterNameReserved(id, p.Name)

                match defaultFits p with
                | Some reason -> MethodRegistrationRefusal.DefaultDoesNotFit(id, p.Name, reason)
                | None -> ()
            if card.Identity.DefinitionHash <> binding.DefinitionHash then
                MethodRegistrationRefusal.DefinitionHashUnbound(
                    id,
                    card.Identity.DefinitionHash,
                    binding.DefinitionHash
                )
            match binding.Operation with
            | Some(operation, version) when operation <> id || version <> card.Identity.Version ->
                MethodRegistrationRefusal.IdentityUnbound(id, card.Identity.Version, operation, version)
            | _ -> ()
            for name in conditions |> List.map _.Name |> List.distinct do
                if refusedByForgeOnly.Contains name then
                    MethodRegistrationRefusal.ConditionNameInvalid(id, name)
            for c in conditions do
                if not (oneLine c.Statement && oneLine c.Remedy) then
                    MethodRegistrationRefusal.ConditionTextInvalid(id, c.Name)
            for name in binding.Checks do
                if not (preconditions.Contains name) then
                    MethodRegistrationRefusal.CheckUndeclared(id, name)
            // A card that breaks a rule has no hash, so nothing generates
            // from it; one that keeps them can still overrun the fragment's
            // budget.
            match Rules.check card, generated card with
            | [], Error refusals
            | (_ :: _ as refusals), _ ->
                for refusal in refusals do
                    MethodRegistrationRefusal.CardInvalid(id, refusal)
            | [], Ok _ -> ()
        ]

    /// Register `bindings`: the method profile, with one tool per card, the
    /// fragment rendered once and `describe_method`; or every refusal, by
    /// name, with nothing registered. No binding registers an empty profile,
    /// whose fragment is empty and which registers no tool.
    let register (bindings: MethodBinding list) : Result<MethodProfile, MethodRegistrationRefusal list> =
        let across = [
            for id, count in bindings |> List.countBy _.Card.Identity.Id do
                if count > 1 && not (String.IsNullOrWhiteSpace id) then
                    MethodRegistrationRefusal.DuplicateId id
            let byTool =
                (MethodProfile.DescribeName, "")
                :: (bindings |> List.map (fun b -> b.Card.Signature.ToolName, b.Card.Identity.Id))

            for tool, owners in byTool |> List.groupBy fst do
                let ids = owners |> List.map snd |> List.filter (fun id -> id <> "")

                // Against describe_method every card naming it is refused;
                // between cards, every one after the first.
                let refused =
                    match ids with
                    | _ when tool = MethodProfile.DescribeName -> ids
                    | [] -> []
                    | _ :: later -> later

                for id in refused do
                    MethodRegistrationRefusal.DuplicateToolName(id, tool)
        ]

        match across @ (bindings |> List.collect check) with
        | [] ->
            bindings
            |> List.map (fun b ->
                match generated b.Card with
                | Ok(tool, fragment) -> {
                    Card = b.Card
                    Grammar = b.Grammar
                    Asserts = b.Asserts
                    ToolDefinition = tool
                    PromptFragment = fragment
                    Tool = b.Build tool
                  }
                | Error refusals -> invalidOp (sprintf "a checked card did not generate: %A" refusals))
            |> MethodProfile.create
            |> Ok
        | refusals -> Error refusals

    /// One card text, read, checked and hashed by the package, then bound.
    let private intake (text: MethodCardText) : Result<MethodBinding, MethodIntakeRefusal list> =
        match MethodCardSource.read text.Source with
        | Error reason -> Error [ MethodIntakeRefusal.Unreadable(text.Source, reason) ]
        | Ok wire ->
            match CardHash.ofText wire with
            | Error refusals ->
                Error(
                    refusals
                    |> List.map (fun r -> MethodIntakeRefusal.Specification(text.Source, r))
                )
            | Ok(_, hash) when hash <> text.Hash ->
                Error [ MethodIntakeRefusal.HashMismatch(text.Source, text.Hash, hash) ]
            | Ok(card, _) -> Ok(text.Bind card)

    /// Register `bindings` and the cards given by their wire text, each read
    /// by the package's codec, checked under its rules and hashed
    /// (`Fuaran.MethodCards.CardHash.ofText`), its hash the one it is cited
    /// by, and then registered exactly as `register` registers a card built
    /// in code. Every refusal comes back together, the specification's by
    /// its own name beside forge's, and nothing is registered.
    let registerWithTexts
        (bindings: MethodBinding list)
        (texts: MethodCardText list)
        : Result<MethodProfile, MethodIntakeRefusal list> =
        let read = texts |> List.map intake

        let unread =
            read
            |> List.collect (fun r ->
                match r with
                | Error refusals -> refusals
                | Ok _ -> [])

        let fromText =
            read
            |> List.choose (fun r ->
                match r with
                | Ok binding -> Some binding
                | Error _ -> None)

        match unread, register (bindings @ fromText) with
        | [], Ok profile -> Ok profile
        | _, registration ->
            let refused =
                match registration with
                | Error refusals -> refusals |> List.map MethodIntakeRefusal.Registration
                | Ok _ -> []

            Error(unread @ refused)