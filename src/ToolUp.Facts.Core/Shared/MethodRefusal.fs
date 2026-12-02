// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

namespace ToolUp.Facts

open Fuaran.MethodCards

// ─── What a method tool refuses a call with ──────────────────────────
//
// A method card is the published `Fuaran.MethodCards.Card`: a versioned,
// hashed description of one analytical method in eight parts. A deployment
// registers cards with the method registry (`MethodRegistry` in
// `ToolUp.Facts.Server`); each registered card becomes one spec tool, an
// entry in the method profile the assistant's prompt carries, and a page
// `describe_method` answers. This is the refusal such a tool answers with,
// read the same way as every spec tool's.

/// What a method tool answers when a call is refused, read the same way as
/// every spec tool's refusal.
[<RequireQualifiedAccess>]
type MethodRefusal =
    /// The spec-tool door refused the call: its arguments, the slice read, the
    /// cap or the assertion.
    | Door of SpecDoorRefusal
    /// The call omits an argument the method requires.
    | MissingArgument of methodId: string * argument: string
    /// An argument is not of the type the method's signature declares.
    | ArgumentMistyped of methodId: string * argument: string * expected: string
    /// An argument names a value outside the closed set the signature admits.
    | ArgumentNotAdmitted of methodId: string * argument: string * admissible: string list
    /// A condition the card declares is not met: a precondition, the
    /// judgement a choice requires, or a refusal of the method's evaluator.
    /// Named by the condition.
    | Unmet of methodId: string * condition: Condition
    /// The evaluator refused with a name the card does not declare.
    | Undeclared of methodId: string * name: string
    /// The call breaks a rule the method card specification states, named as
    /// the specification names it (`ArgumentOutOfRange`, …), with its remedy
    /// and where in the call.
    | Specification of methodId: string * refusal: Refusal

    interface ISpecRefusal with
        member this.Name =
            match this with
            | MethodRefusal.Door door -> (door :> ISpecRefusal).Name
            | MethodRefusal.MissingArgument _ -> "MissingArgument"
            | MethodRefusal.ArgumentMistyped _ -> "ArgumentMistyped"
            | MethodRefusal.ArgumentNotAdmitted _ -> "ArgumentNotAdmitted"
            | MethodRefusal.Unmet(_, condition) -> condition.Name
            | MethodRefusal.Undeclared _ -> "UndeclaredRefusal"
            | MethodRefusal.Specification(_, refusal) -> refusal.Name

        member this.Remedy =
            match this with
            | MethodRefusal.Door door -> (door :> ISpecRefusal).Remedy
            | MethodRefusal.MissingArgument(methodId, argument) ->
                sprintf "method '%s' requires the argument '%s'; add it" methodId argument
            | MethodRefusal.ArgumentMistyped(methodId, argument, expected) ->
                sprintf "method '%s' reads the argument '%s' as %s; write it so" methodId argument expected
            | MethodRefusal.ArgumentNotAdmitted(methodId, argument, admissible) ->
                sprintf
                    "method '%s' admits the argument '%s' as one of %s; write one of them"
                    methodId
                    argument
                    (admissible |> List.map (sprintf "'%s'") |> String.concat ", ")
            | MethodRefusal.Unmet(methodId, condition) ->
                sprintf "method '%s' requires that %s; %s" methodId condition.Statement condition.Remedy
            | MethodRefusal.Undeclared(methodId, name) ->
                sprintf
                    "method '%s' refused the call as '%s', which its card does not declare; read the method with describe_method and call it within its preconditions"
                    methodId
                    name
            | MethodRefusal.Specification(methodId, refusal) ->
                sprintf "method '%s': %s (at %s)" methodId refusal.Remedy refusal.At

        member this.Admissible =
            match this with
            | MethodRefusal.Door door -> (door :> ISpecRefusal).Admissible
            | MethodRefusal.ArgumentNotAdmitted(_, _, admissible) -> admissible
            | _ -> []