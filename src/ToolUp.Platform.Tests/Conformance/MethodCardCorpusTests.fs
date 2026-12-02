// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

/// Forge's method registry certified against the method card package's
/// corpus (`card-fixtures/` of the public repository
/// `Fuaran-Data/fuaran-method-cards`, pinned in `fixtures/method-cards/pin.json`).
///
/// Each corpus card registers through `MethodRegistry.register` like any
/// card a deployment registers. The tool definition and the prompt fragment
/// the registry generated for it are the corpus's `tool.json` and
/// `prompt.json`, byte for byte; the declaration the tool publishes splices
/// each generated property verbatim; the profile's entry is the fragment's
/// text. The validator's verdicts over the card's vectors and the result
/// envelope over its run are the corpus's `validation.json` and
/// `envelope.json`, byte for byte.
///
/// The drift check reads no network: every fixture's SHA-256 is the one the
/// pin records at its tag, no unpinned file sits beside them, and the tag is
/// the version of the package this repository builds against. A fixture
/// copied from another tag, or a package raised without re-pinning, is red
/// and names the tag to re-pin at.
module ToolUp.Platform.Tests.MethodCardCorpusTests

open System
open System.IO
open System.Reflection
open System.Security.Cryptography
open System.Text.Json
open Expecto
open Fuaran.Core
open Fuaran.MethodCards
open ToolUp.Platform
open ToolUp.Facts

let private root =
    Path.Combine(AppContext.BaseDirectory, "fixtures", "method-cards")

let private cardDirs = [ "kmeans"; "weighted-mean"; "linear-trend" ]

let private text (dir: string) (name: string) =
    File.ReadAllText(Path.Combine(root, dir, name))

let private ok (what: string) (r: Result<'a, 'e>) : 'a =
    match r with
    | Ok v -> v
    | Error e -> failtestf "%s: %A" what e

let private cardOf (dir: string) : Card =
    CardCodec.read (text dir "card.json") |> ok $"%s{dir}/card.json"

/// An evaluator that implements the card's definition and evaluates
/// nothing: registration and declaration are what this pack certifies.
let private stub (card: Card) : MethodEvaluator = {
    DefinitionHash = card.Identity.DefinitionHash
    Checks = Map.empty
    Asserts = []
    Evaluate = fun _ _ -> async { return Error "Undocumented" }
}

let private registeredOf (card: Card) : RegisteredMethod =
    match MethodRegistry.register [ MethodTool.bind card (stub card) ] with
    | Ok profile -> profile.Methods |> List.exactlyOne
    | Error refusals -> failtestf "%s does not register: %A" card.Identity.Id refusals

let private file (what: string) (v: JVal) : string = Wire.writeFile v |> ok what

let private memberOf (name: string) (v: JVal) : JVal option =
    match v with
    | JObj members -> members |> List.tryFind (fun (k, _) -> k = name) |> Option.map snd
    | _ -> None

let private artefactTests =
    testList "the four artefacts of each corpus card regenerate byte for byte" [
        for dir in cardDirs do
            test $"%s{dir}: the registered tool definition is tool.json" {
                let registered = registeredOf (cardOf dir)

                Expect.equal
                    (file "tool" registered.ToolDefinition)
                    (text dir "tool.json")
                    $"%s{dir}/tool.json regenerates byte for byte"
            }

            test $"%s{dir}: the registered prompt fragment is prompt.json" {
                let registered = registeredOf (cardOf dir)

                Expect.equal
                    (file "prompt" registered.PromptFragment)
                    (text dir "prompt.json")
                    $"%s{dir}/prompt.json regenerates byte for byte"
            }

            test $"%s{dir}: the validator's verdicts over the vectors are validation.json" {
                let card = cardOf dir

                let vectors =
                    Wire.read (text dir "vectors.json")
                    |> Result.mapError (fun reason -> [ reason ])
                    |> ok "vectors.json"
                    |> Corpus.decodeVectors
                    |> ok "vectors.json"

                Expect.equal
                    (Corpus.validation card vectors |> ok "validation" |> file "validation")
                    (text dir "validation.json")
                    $"%s{dir}/validation.json regenerates byte for byte"
            }

            test $"%s{dir}: the result envelope over the run is envelope.json" {
                let card = cardOf dir

                let run =
                    Wire.read (text dir "run.json")
                    |> Result.mapError (fun reason -> [ reason ])
                    |> ok "run.json"
                    |> ResultEnvelope.decodeRun
                    |> ok "run.json"

                Expect.equal
                    (ResultEnvelope.generate card run |> ok "envelope" |> file "envelope")
                    (text dir "envelope.json")
                    $"%s{dir}/envelope.json regenerates byte for byte"
            }

            test $"%s{dir}: the published declaration splices each generated property, and the entry is the fragment" {
                let card = cardOf dir

                let profile =
                    MethodRegistry.register [ MethodTool.bind card (stub card) ]
                    |> ok card.Identity.Id

                let registered = List.exactlyOne profile.Methods
                let definition = registered.Tool.Definition

                let properties =
                    registered.ToolDefinition
                    |> memberOf "inputSchema"
                    |> Option.bind (memberOf "properties")

                match properties with
                | Some(JObj properties) ->
                    Expect.equal
                        (definition.Parameters
                         |> List.skip SpecTool.sliceParameters.Length
                         |> List.map _.Name)
                        (properties |> List.map fst)
                        "the slice, then the generated properties in their order"

                    for name, property in properties do
                        let published = definition.Parameters |> List.find (fun p -> p.Name = name)
                        Expect.equal published.Type (Wire.write property |> ok name) $"'%s{name}' verbatim"
                | other -> failtestf "the tool definition carries no properties: %A" other

                match
                    registered.ToolDefinition |> memberOf "description", registered.ToolDefinition |> memberOf "name"
                with
                | Some(JStr description), Some(JStr name) ->
                    Expect.equal definition.Description description "the generated description"
                    Expect.equal definition.Name name "the generated name"
                | other -> failtestf "the tool definition carries no name and description: %A" other

                match registered.PromptFragment |> memberOf "text" with
                | Some(JStr entry) -> Expect.stringContains profile.Fragment entry "the profile's entry is the fragment"
                | other -> failtestf "the fragment carries no text: %A" other
            }
    ]

/// The pin: where the corpus was copied from, and each file's SHA-256 there.
type private Pin = {
    Repository: string
    Package: string
    Tag: string
    Commit: string
    Files: (string * string) list
}

let private pin: Lazy<Pin> =
    lazy
        (use document = JsonDocument.Parse(File.ReadAllText(Path.Combine(root, "pin.json")))
         let r = document.RootElement
         let str (name: string) = r.GetProperty(name).GetString()

         {
             Repository = str "repository"
             Package = str "package"
             Tag = str "tag"
             Commit = str "commit"
             Files = [
                 for f in r.GetProperty("files").EnumerateArray() do
                     f.GetProperty("path").GetString(), f.GetProperty("sha256").GetString()
             ]
         })

let private sha256 (path: string) : string =
    File.ReadAllBytes path
    |> SHA256.HashData
    |> Convert.ToHexString
    |> _.ToLowerInvariant()

let private driftTests =
    testList "the corpus is the pinned tag's" [
        test "every fixture's SHA-256 is the one the pin records" {
            let p = pin.Force()
            Expect.equal p.Files.Length (cardDirs.Length * 7) "seven files per card: three inputs, four artefacts"

            for path, expected in p.Files do
                Expect.equal
                    (sha256 (Path.Combine(root, path)))
                    expected
                    $"%s{path} drifted from %s{p.Repository} at %s{p.Tag}: copy it again from that tag"
        }

        test "no unpinned file sits beside the pinned ones" {
            let p = pin.Force()
            let pinned = p.Files |> List.map fst |> Set.ofList

            let present =
                Directory.GetFiles(root, "*.json", SearchOption.AllDirectories)
                |> Array.map (fun f -> Path.GetRelativePath(root, f).Replace('\\', '/'))
                |> Array.filter (fun f -> f <> "pin.json")
                |> Set.ofArray

            Expect.equal present pinned $"the files present are the files pinned at %s{p.Tag}"
        }

        test "the pinned tag is the version of the package this repository builds against" {
            let p = pin.Force()

            let version =
                match typeof<Card>.Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>() with
                | null -> string (typeof<Card>.Assembly.GetName().Version)
                | attribute -> attribute.InformationalVersion.Split('+').[0]

            Expect.equal p.Package (typeof<Card>.Assembly.GetName().Name) "the package pinned"

            Expect.equal
                p.Tag
                ("v" + version)
                $"the corpus is pinned at %s{p.Tag} and %s{p.Package} %s{version} is referenced: re-pin the corpus at v%s{version} of %s{p.Repository}"

            Expect.isTrue (p.Commit.Length = 40) "the tag's commit, in full"
        }
    ]

let tests = testList "Method card corpus" [ artefactTests; driftTests ]