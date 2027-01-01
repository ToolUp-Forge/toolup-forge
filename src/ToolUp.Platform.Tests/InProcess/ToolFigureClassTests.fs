// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.Platform.Tests.InProcess.ToolFigureClassTests

// ─── Whether a tool's result can carry a figure ──────────────────────
//
// `AIToolEffects.mayCarryFigure` answers from the tool's declared effects.
// A tool that says it carries no figure is believed by whatever reads that
// answer, so each one the SDK ships is called here, as the composition
// registers it, over a fact store that holds known values.
//
// A NEW TOOL THAT DECLARES NO READING EFFECT NEEDS A ROW IN `called`. The
// declarations are read from the sources, because no composition registers
// every tool the SDK ships.

open System
open System.IO
open System.Text.RegularExpressions
open Expecto
open Microsoft.AspNetCore.Http
open Microsoft.Extensions.DependencyInjection
open ToolUp.Platform
open ToolUp.Platform.BlobStorage
open ToolUp.Platform.Grounding
open ToolUp.Platform.Scope.StorageScopeResolver
open ToolUp.Platform.VectorKnowledgeTypes
open ToolUp.Platform.Infra
open ToolUp.Platform.Config
open ToolUp.Platform.Compose
open ToolUp.AI
open ToolUp.AI.AIToolRegistry
open ToolUp.Facts
open ToolUp.Platform.Tests
open ToolUp.Platform.Tests.Contracts.InMemoryBlobStorage
open ToolUp.Platform.Tests.InProcess.FactRenderToolTests.RenderFixtures

// ─── The tools the pack calls ────────────────────────────────────────

/// A shipped tool classed as carrying no figure.
type private Called = {
    /// The source that declares it, from the repository root.
    DeclaredIn: string
    /// Its definition's `Name`, as that source writes it.
    DeclaredAs: string
    /// The name it registers under.
    Tool: string
    /// The arguments of each call, and text its answer holds.
    Calls: (string * string) list
}

let private called: Called list = [
    {
        DeclaredIn = "src/ToolUp.Facts.Server/Server/MethodProfile.fs"
        DeclaredAs = "DescribeName"
        Tool = MethodProfile.DescribeName
        Calls = [
            sprintf """{"method":"%s"}""" PipelineTool.OperationId, "\"examples\""
            sprintf """{"method":"%s"}""" PipelineTool.Name, "\"examples\""
            """{"method":"daily-trade"}""", "refused the request"
            "{}", "refused the request"
        ]
    }
]

// ─── A composed deployment over seeded facts ─────────────────────────

/// The tools a deployment with a fact store and one method card registers,
/// and a request in the scope its facts are seeded in.
let private deployment () : RegisteredTool list * HttpContext =
    let methods =
        match MethodRegistry.register [ PipelineCard.binding None false ] with
        | Ok profile -> profile
        | Error refusals -> failtestf "registration refused: %A" refusals

    let app =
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
        |> FactsCompose.withOptions {
            FactsComposeOptions.defaults with
                FactTableWriter = true
                Methods = Some methods
        }

    let services = ServiceCollection()
    services.AddSingleton<IBlobStorage>(InMemoryBlobStorage()) |> ignore

    services.AddSingleton<IEventStore>(InMemoryEventStore.InMemoryEventStore())
    |> ignore

    services.AddSingleton<IMetricRegistry>(registry) |> ignore
    services.AddSingleton<IFactTableRegistry>(tables) |> ignore

    ServerApp.serviceConfig app
    |> Option.iter (fun configure -> configure services |> ignore)

    let provider = services.BuildServiceProvider()
    let scopeId = "team-" + Guid.NewGuid().ToString "N"

    let scope =
        ScopeResolution.ofStorageScope {
            ScopeId = scopeId
            Container = "container-" + scopeId
            Persist = true
        }

    seed (provider.GetRequiredService<IFactTableWriter>()) scope trade "revenue"

    let request = DefaultHttpContext()
    request.RequestServices <- provider
    ScopeResolution.carry request scope
    AccessContexts.stampUserId request.Items "user-1"

    app.AITools
    |> List.map (fun (definition, execute) -> createTool definition execute),
    request

let private toolNamed (name: string) (tools: RegisteredTool list) : RegisteredTool =
    tools
    |> List.tryFind (fun t -> t.Definition.Name = name)
    |> Option.defaultWith (fun () -> failtestf "the composition registers no tool '%s'" name)

/// The values the facts are seeded with.
let private seededValues: decimal list = [
    for day in 0..2 do
        for site in [ "s1"; "s2" ] do
            revenueOn day site
]

/// The numbers in `text` that state a seeded value, at the precision they are
/// written to. A comma is read both as grouping and as a separator, and a
/// hyphen never as a sign.
let private seededFiguresIn (text: string) : string list =
    AnswerVerifier.extractTokens text
    @ AnswerVerifier.extractTokens (text.Replace(',', ' '))
    |> List.map _.Text
    |> List.distinct
    |> List.filter (fun token ->
        match AnswerVerifier.Canonical.parse token with
        | Some(value, precision) ->
            seededValues
            |> List.exists (AnswerVerifier.Canonical.valuesMatch precision (abs value))
        | None -> false)

/// What is wrong with a tool's claim to carry no figure, over `calls`.
let private faultsOf (request: HttpContext) (tool: RegisteredTool) (calls: (string * string) list) : string list = [
    let name = tool.Definition.Name

    if AIToolEffects.mayCarryFigure tool.Definition then
        sprintf "%s is classed as able to carry a figure: remove its row" name

    for args, holds in calls do
        let answer = tool.Execute request args |> Async.RunSynchronously

        if not (answer.Contains holds) then
            sprintf "%s answered %s without '%s': %s" name args holds answer

        for figure in seededFiguresIn answer do
            sprintf "%s answered %s with the seeded figure %s" name args figure
]

// ─── The declarations in the sources ─────────────────────────────────

/// What a source's effect declaration says.
type private Declared =
    | MayCarry
    | NoFigure of declaredAs: string
    /// An expression the scan cannot read, which would otherwise hide a tool.
    | Unreadable of expression: string

/// Comments, strings and character literals, in reading order.
let private notCode =
    Regex(
        "//[^\n]*"
        + @"|\(\*(?!\))[\s\S]*?\*\)"
        + "|\"\"\"[\\s\\S]*?\"\"\""
        + @"|'(?:\\.|[^\\'])'"
        + "|(?:@\\$?|\\$@)\"(?:\"\"|[^\"])*\""
        + "|\"(?:\\\\.|[^\"\\\\])*\"",
        RegexOptions.Compiled
    )

/// `source` with everything `notCode` matches blanked, every offset kept.
let private codeOf (source: string) : string =
    notCode.Replace(source, (fun (m: Match) -> Regex.Replace(m.Value, "[^\r\n]", " ")))

let private effectNamed (name: string) : ToolEffect option =
    match name with
    | "ReadFacts" -> Some ReadFacts
    | "ComputeFacts" -> Some ComputeFacts
    | "ReadContent" -> Some ReadContent
    | "WriteState" -> Some(WriteState "scope")
    | "Egress" -> Some(Egress "destination")
    | "Spend" -> Some(Spend "budget")
    | "External" -> Some(External "capability")
    | "EmitsActions" -> Some EmitsActions
    | _ -> None

let private withEffects (effects: ToolEffectDeclaration) : AIToolDefinition = {
    FactQueryTool.definition with
        Effects = effects
}

/// The effects of a literal list's items, or `None` when one is not a case.
let private effectsIn (items: string) : ToolEffect list option =
    let read =
        items.Split([| ';'; '\n' |], StringSplitOptions.RemoveEmptyEntries ||| StringSplitOptions.TrimEntries)
        |> List.ofArray
        |> List.map (fun item -> effectNamed (Regex.Match(item, @"^(?:ToolEffect\.)?(\w+)").Groups[1].Value))

    if List.forall Option.isSome read then
        Some(List.choose id read)
    else
        None

let private indentOf (line: string) : int = line.Length - line.TrimStart().Length

/// The `Name` of the definition whose `Effects` field the expression on line
/// `at` belongs to, as the source writes it. A definition's fields share one
/// indentation, which tells its `Name` from a parameter's.
let private declaredAs (source: string) (code: string) (at: int) : string =
    let codeLines = code.Split('\n')
    let blank (i: int) = String.IsNullOrWhiteSpace codeLines[i]

    let field (name: string) (i: int) =
        Regex.IsMatch(codeLines[i], sprintf @"^\s*%s\s*=" name)

    let effectsLine =
        seq { at .. -1 .. 0 }
        |> Seq.tryFind (fun i -> field "Effects" i)
        |> Option.filter (fun e ->
            Seq.forall (fun i -> blank i || indentOf codeLines[i] > indentOf codeLines[e]) (seq { e + 1 .. at }))

    effectsLine
    |> Option.bind (fun e ->
        let column = indentOf codeLines[e]

        seq { e - 1 .. -1 .. 0 }
        |> Seq.takeWhile (fun i -> blank i || indentOf codeLines[i] >= column)
        |> Seq.tryFind (fun i -> field "Name" i && indentOf codeLines[i] = column))
    |> Option.map (fun i ->
        let line = source.Split('\n')[i]
        line.Substring(line.IndexOf '=' + 1).Trim())
    |> Option.defaultValue "(no definition's Name beside it)"

/// Every effect declaration `source` writes.
let private declarationsIn (source: string) : Declared list =
    let code = codeOf source

    let lineAt (index: int) =
        Contracts.ArchitectureFitness.lineOf code index - 1

    let lineText (index: int) =
        let line = source.Split('\n')[lineAt index]
        line.Trim()

    let classed (index: int) (effects: ToolEffectDeclaration) =
        if AIToolEffects.mayCarryFigure (withEffects effects) then
            MayCarry
        else
            NoFigure(declaredAs source code (lineAt index))

    [
        for m in Regex.Matches(code, @"\bToolEffectDeclaration\.(\w+)(?:\s*\[([^\[\]]*)\])?") do
            match m.Groups[1].Value with
            | "readFacts" -> classed m.Index ToolEffectDeclaration.readFacts
            | "readContent" -> classed m.Index ToolEffectDeclaration.readContent
            | "computeFacts" -> classed m.Index ToolEffectDeclaration.computeFacts
            | "declare" when m.Groups[2].Success ->
                match effectsIn m.Groups[2].Value with
                | Some effects -> classed m.Index (ToolEffectDeclaration.declare effects)
                | None -> Unreadable(lineText m.Index)
            | "classes"
            | "describe"
            | "UndeclaredEffects"
            // Matched by name below, qualified or not.
            | "DeclaredEffects" -> ()
            | _ -> Unreadable(lineText m.Index)

        // A pattern has its arrow after it; anything else builds the case
        // without `ToolEffectDeclaration.declare`, whose argument is read above.
        for m in Regex.Matches(code, @"\bDeclaredEffects\b(?![^\n]*->)") do
            Unreadable(lineText m.Index)
    ]

/// The shipped sources: every `.fs` under `src/` outside a test project.
let private shippedSources () : (string * string) list =
    let root = Contracts.ArchitectureFitness.repoRoot ()

    Directory.EnumerateFiles(Path.Combine(root, "src"), "*.fs", SearchOption.AllDirectories)
    |> Seq.map (fun file -> Path.GetRelativePath(root, file).Replace('\\', '/'))
    |> Seq.filter (fun file ->
        file.Split '/'
        |> Array.forall (fun segment ->
            segment <> "bin"
            && segment <> "obj"
            && segment <> "node_modules"
            && segment <> "fable_modules"
            && not (segment.EndsWith ".Tests")
            && not (segment.Contains ".Tests."))
        // The file that defines the declaration, rather than making one.
        && file <> "src/ToolUp.Platform.Core/Shared/Types/ModuleAITypes.fs")
    |> Seq.map (fun file -> file, File.ReadAllText(Path.Combine(root, file)))
    |> List.ofSeq

/// What is wrong between the declarations in `sources` and the rows of `rows`:
/// a tool that says it carries no figure and is not called, a row whose tool
/// is gone, and a declaration the scan cannot read.
let private uncalled (rows: Called list) (sources: (string * string) list) : string list =
    let declared =
        sources
        |> List.collect (fun (file, source) -> declarationsIn source |> List.map (fun d -> file, d))

    let noFigure =
        declared
        |> List.choose (function
            | file, NoFigure name -> Some(file, name)
            | _ -> None)
        |> List.countBy id
        |> Map.ofList

    let rowed = rows |> List.countBy (fun r -> r.DeclaredIn, r.DeclaredAs) |> Map.ofList

    let missing (a: Map<string * string, int>) (b: Map<string * string, int>) =
        a
        |> Map.toList
        |> List.filter (fun (key, count) -> count > (Map.tryFind key b |> Option.defaultValue 0))
        |> List.map fst

    [
        for file, name in missing noFigure rowed do
            sprintf
                "%s declares a tool (Name = %s) whose effects say it carries no figure, and this pack does not call it: add a row to `called`, or declare what it reads"
                file
                name

        for file, name in missing rowed noFigure do
            sprintf "`called` has a row for %s in %s, which declares no such tool" name file

        for file, declaration in declared do
            match declaration with
            | Unreadable expression ->
                sprintf
                    "%s declares effects this pack cannot read (%s): write them as a list literal given to `ToolEffectDeclaration.declare`"
                    file
                    expression
            | MayCarry
            | NoFigure _ -> ()
    ]

// ─── The pack ────────────────────────────────────────────────────────

/// A source declaring one tool, its `Effects` field as `effects` writes it.
let private sourceOf (effects: string) : string =
    sprintf
        """
    let definition: AIToolDefinition = {
        Name = "new_tool"
        Parameters = [
            {
                Name = "parameter"
                Type = "string"
            }
        ]
        %s
    }
"""
        effects

let private uncalledIn (source: string) : string list =
    uncalled [] [ "src/New/Tool.fs", source ]

[<Tests>]
let tests =
    testList "whether a tool's result can carry a figure" [
        test "the answer follows the declared effects, and an undeclared tool's is the cautious one" {
            let answer = withEffects >> AIToolEffects.mayCarryFigure
            Expect.isTrue (answer UndeclaredEffects) "undeclared"
            Expect.isFalse (answer (ToolEffectDeclaration.declare [])) "no effects"

            for effect, expected in
                [
                    ReadFacts, true
                    ComputeFacts, true
                    ReadContent, true
                    WriteState "orders", false
                    Egress "api.example.com", true
                    Spend "model", true
                    External "capability", true
                    EmitsActions, false
                ] do
                let label = ToolEffect.describe effect
                Expect.equal (answer (ToolEffectDeclaration.declare [ effect ])) expected label

                Expect.equal
                    (answer (ToolEffectDeclaration.declare [ effect; WriteState "orders"; EmitsActions ]))
                    expected
                    (label + " beside effects that carry none")
        }

        test "every shipped tool that says it carries no figure returns none of the seeded ones" {
            let tools, request = deployment ()

            let faults =
                called
                |> List.collect (fun row -> faultsOf request (toolNamed row.Tool tools) row.Calls)

            Expect.isEmpty faults (String.concat "\n" faults)
        }

        test "every tool the composition registers as carrying no figure is called" {
            let tools, _ = deployment ()

            Expect.equal
                (tools
                 |> List.map _.Definition
                 |> List.filter (AIToolEffects.mayCarryFigure >> not)
                 |> List.map _.Name)
                (called |> List.map _.Tool)
                "the registered tools and the rows"
        }

        test "a tool that says it carries no figure and returns a seeded one is caught" {
            let tools, request = deployment ()
            let reader = toolNamed FactQueryTool.definition.Name tools

            let mislabelled = {
                reader with
                    Definition = withEffects (ToolEffectDeclaration.declare [])
            }

            let faults =
                faultsOf request mislabelled [
                    """{"subject_hierarchy":"sites","subject_path":"north>s2","metric":"revenue"}""", "facts"
                ]

            Expect.exists faults (fun f -> f.Contains DistinctiveDigits) (sprintf "the seeded value: %A" faults)
        }

        test "a seeded value is found however it is written" {
            for text in
                [
                    "987654.32"
                    "£987,654.32"
                    "987,654"
                    "north-987654.3"
                    "[1,987654.32,2]"
                    "[1000,1100]"
                ] do
                Expect.isNonEmpty (seededFiguresIn text) text

            Expect.isEmpty (seededFiguresIn "3 days from 2026-10-01, 999 rows") "numbers no fact states"
        }

        test "every shipped declaration that says a tool carries no figure is called" {
            let sources = shippedSources ()
            let faults = uncalled called sources
            Expect.isEmpty faults (String.concat "\n" faults)

            Expect.isGreaterThan
                (sources |> List.sumBy (snd >> declarationsIn >> List.length))
                40
                "the scan reads the shipped declarations"
        }

        test "a declaration that says a tool carries no figure is reported until it is called" {
            for effects in
                [
                    "Effects = ToolEffectDeclaration.declare []"
                    "Effects = ToolEffectDeclaration.declare [ WriteState \"orders\"; ToolEffect.EmitsActions ]"
                    "Effects =\n            match tool with\n            | Save -> ToolEffectDeclaration.declare [ WriteState \"orders\" ]\n            | _ -> ToolEffectDeclaration.readFacts"
                ] do
                match uncalledIn (sourceOf effects) with
                | [ fault ] -> Expect.stringContains fault "Name = \"new_tool\"" effects
                | other -> failtestf "expected one fault for %s, got %A" effects other

            match uncalledIn "let effectsOf () =\n    ToolEffectDeclaration.declare []\n" with
            | [ fault ] -> Expect.stringContains fault "no definition's Name" "outside a definition"
            | other -> failtestf "expected one fault, got %A" other
        }

        test "a declaration the scan cannot read is reported, never passed over" {
            for effects in
                [
                    "Effects = ToolEffectDeclaration.declare effects"
                    "Effects = ToolEffectDeclaration.declare [ other ]"
                    "Effects = ToolEffectDeclaration.ofPolicy"
                    "Effects = DeclaredEffects Set.empty"
                ] do
                match uncalledIn (sourceOf effects) with
                | [ fault ] -> Expect.stringContains fault "cannot read" effects
                | other -> failtestf "expected one fault for %s, got %A" effects other
        }

        test "a reading declaration, a pattern, a comment and a string are no fault" {
            for effects in
                [
                    "Effects = ToolEffectDeclaration.readFacts"
                    "Effects = ToolEffectDeclaration.declare [\n            ReadContent\n            WriteState \"orders\"\n        ]"
                    "Effects = effects"
                    "Effects = UndeclaredEffects"
                    "// ToolEffectDeclaration.declare []"
                    "Description = \"ToolEffectDeclaration.declare []\""
                    "| DeclaredEffects effects -> Set.isEmpty effects"
                ] do
                Expect.isEmpty (uncalledIn (sourceOf effects)) effects
        }

        test "a row whose tool is gone is reported" {
            match uncalled called [] with
            | [ fault ] -> Expect.stringContains fault "declares no such tool" "the stale row"
            | other -> failtestf "expected one fault, got %A" other
        }
    ]