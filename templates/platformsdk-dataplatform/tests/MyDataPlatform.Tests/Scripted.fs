module MyDataPlatform.Tests.Scripted

open System
open System.Text.Json
open ToolUp.Platform
open ToolUp.Platform.AI
open ToolUp.Platform.Infra.IEmbeddingProvider
open ToolUp.AI
open ToolUp.Platform.Infra

// ─── A scripted model and a constant embedder ─────────────────────
//
// The end-to-end test runs the real composition with no network and no API
// key. The model is the one part replaced: it reads facts through the fact
// tools, then writes the report citing one, or answers a chat question from
// them, as a model is asked to.

/// The report the model writes once it has read a fact: the headline cites
/// the fact by id; the other sections carry no figure at all.
let private answer (factId: string) (rendering: string) =
    JsonSerializer.Serialize {|
        sections = [
            {|
                id = "headline"
                paragraphs = [ $"The uk-web site took [[Revenue|{rendering}|{factId}]] on the day." ]
            |}
            {|
                id = "drivers"
                paragraphs = [ "Search led the channels on revenue." ]
            |}
            {|
                id = "questions"
                paragraphs = [ "Is the social channel's order value holding up?" ]
            |}
        ]
    |}

/// The question the chat test asks whose answer the gate can check whole: a
/// recorded figure, the dates the extract covers, and a difference it can
/// re-derive from two Facts.
[<Literal>]
let GroundedQuestion = "How did uk-web's revenue move across the extract?"

/// The question the chat test asks whose answer adds a figure no Fact holds.
[<Literal>]
let UngroundedQuestion = "What will uk-web take next week?"

/// The figure the ungrounded answer invents: no Fact holds it.
[<Literal>]
let InventedFigure = "£95,000"

/// The number a fact's canonical rendering states, read the way the gate
/// reads it: the digits, with any currency sign and grouping dropped.
let private valueOf (rendering: string) =
    Decimal.Parse(
        String(
            rendering
            |> Seq.filter (fun c -> Char.IsDigit c || c = '.' || c = '-')
            |> Array.ofSeq
        ),
        Globalization.CultureInfo.InvariantCulture
    )

/// The chat answer to `question`, written from the facts `query_facts`
/// returned, as a model is asked to: quoting each rendering exactly.
let private chatAnswer (question: string) (facts: JsonElement list) =
    let rendering (fact: JsonElement) =
        fact.GetProperty("rendering").GetString()

    match facts with
    | first :: second :: _ when question.Contains GroundedQuestion ->
        let a, b = rendering first, rendering second

        let prefix =
            String(a |> Seq.takeWhile (fun c -> not (Char.IsDigit c)) |> Array.ofSeq)

        // Stated at the renderings' own precision: a difference of two whole
        // amounts claims no pence.
        let places =
            match a.IndexOf '.' with
            | -1 -> 0
            | point -> a.Length - point - 1

        let difference =
            (abs (valueOf a - valueOf b)).ToString($"N{places}", Globalization.CultureInfo.InvariantCulture)

        $"Between 2026-01-12 and 2026-01-13, uk-web's daily revenue was {a} on one day and {b} on the other: a difference of {prefix}{difference}."
    | first :: _ when question.Contains UngroundedQuestion ->
        $"uk-web's revenue on a recorded day was {rendering first}. Next week it will take {InventedFigure}."
    | _ -> failwithf "the chat script has no answer to %s over %d facts" question facts.Length

/// The facts a `query_facts` result carries.
let private factsOf (content: string) =
    match (JsonDocument.Parse content).RootElement.TryGetProperty "facts" with
    | true, facts -> facts.EnumerateArray() |> List.ofSeq
    | _ -> failwithf "query_facts returned no facts: %s" content

/// The turn's question: the last message the user wrote, not a tool result.
let private questionOf (messages: AIProviderMessage list) =
    messages
    |> List.filter (fun m -> m.Role = "user" && List.isEmpty m.ToolResults)
    |> List.tryLast
    |> Option.map _.Content
    |> Option.defaultValue ""

let private isChat (question: string) =
    question.Contains GroundedQuestion || question.Contains UngroundedQuestion

/// First turn: ask the fact tools for the uk-web site's revenue. Second
/// turn: for the daily report, write it citing the first fact returned; for
/// a chat question, answer it from the facts returned.
type ScriptedModel() =
    interface IAIProvider with
        member _.Capabilities = {
            Streaming = false
            ToolUse = true
            Vision = false
            SupportsPromptCaching = false
            SupportsTriage = false
            TriageModelId = None
            ProviderName = "scripted"
            Model = "scripted-model"
        }

        member _.SendMessage(messages, _tools, _systemPrompt, _onStream, _retryPolicy) = async {
            match messages |> List.collect _.ToolResults |> List.tryLast with
            | None ->
                return
                    Ok {
                        Content = ""
                        ToolCalls = [
                            {
                                Id = Guid.NewGuid().ToString()
                                Name = "query_facts"
                                Arguments =
                                    """{"subject_hierarchy":"site","subject_path":"uk-web","metric":"revenue"}"""
                            }
                        ]
                        StopReason = StopReason.ToolUse
                        Usage = None
                    }
            | Some result ->
                let facts = factsOf result.Content
                let question = questionOf messages

                let content =
                    match facts with
                    | _ when isChat question -> chatAnswer question facts
                    | fact :: _ ->
                        answer (fact.GetProperty("factId").GetString()) (fact.GetProperty("rendering").GetString())
                    | [] -> failwithf "query_facts returned no fact: %s" result.Content

                return
                    Ok {
                        Content = content
                        ToolCalls = []
                        StopReason = StopReason.EndTurn
                        Usage = None
                    }
        }

        member this.SendStructuredMessage(messages, tools, systemPrompt, schema, retryPolicy) =
            IAIProviderDefaults.sendStructuredViaFallback
                (this :> IAIProvider)
                messages
                tools
                systemPrompt
                schema
                retryPolicy

/// Every caller resolves the scripted model.
type ScriptedFactory(provider: IAIProvider) =
    interface IAIProviderFactory with
        member _.Available = []
        member _.PlatformDescriptors = []
        member _.PlatformDescriptor = None
        member _.Resolve _ = async { return Ok provider }
        member _.TryResolveByLabel(_, _) = async { return Error NoProviderConfigured }
        member _.BuildPlatform(_, _, _) = None

let private unit: float32 array =
    Array.init 8 (fun i -> if i = 0 then 1.0f else 0.0f)

/// An embedder that maps every text to one vector: retrieval is not under
/// test here, and a real embedding model would download weights.
let constantEmbedder =
    { new IEmbeddingProvider with
        member _.GenerateEmbedding _ = async { return unit }
        member _.GenerateEmbeddings texts = async { return texts |> Seq.map (fun _ -> unit) |> Seq.toArray }
        member _.ProviderId = "constant"
        member _.ModelId = "constant"
        member _.Dimensions = 8
    }