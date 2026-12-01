module ToolUp.Platform.Tests.InProcess.KnowledgeCitationTests

open System
open System.Text.Json
open System.Threading
open Expecto
open Microsoft.AspNetCore.Http
open Microsoft.Extensions.DependencyInjection
open Microsoft.Extensions.Hosting
open ToolUp.Platform
open ToolUp.Platform.BlobStorage
open ToolUp.Platform.Narrative
open ToolUp.Platform.VectorKnowledgeTypes
open ToolUp.Platform.Infra.IRetrievalPipeline
open ToolUp.Platform.Compose
open ToolUp.Facts
open ToolUp.AI.GroundedNarrativeRun
open ToolUp.KnowledgeBase.Server.KnowledgeCollections
open ToolUp.KnowledgeBase.Server.KnowledgeCitableReference
open SharedTypes
open KnowledgeBase.ServerIndexStorage
open ToolUp.Platform.Tests.Contracts.InMemoryBlobStorage

// ─── Knowledge cited for context ─────────────────────────────────────
//
// A `knowledge:` reference names a passage of a declared collection's file.
// It resolves current while the composition declares the file's bytes,
// superseded when the document moved on, withheld when the collection's
// audience does not admit the reader, and unresolved otherwise; the gate
// refuses a figure whose only citation is one; and a narrative is given the
// knowledge tool only when it reads a collection.

let private hex (c: char) = String(c, 64)

let private tradingHash = hex 'a'
let private oldTradingHash = hex 'b'
let private riskHash = hex 'c'
let private minutesHash = hex 'd'

let private file (collectionId: string) (source: string) (hash: string) : VerifiedCollectionFile = {
    CollectionId = collectionId
    File = {
        Source = source
        ContentHash = "sha256:" + hash
    }
    Path = source
}

let private policies: KnowledgeCollection = {
    Id = "policies"
    DisplayName = "Trading policies"
    Description = "The firm's trading and risk policies."
    Sources = [
        KnowledgeCollectionSource.Files [ (file "policies" "knowledge/trading.md" tradingHash).File ]
    ]
    Audience = KnowledgeCollectionAudience.Authenticated
}

let private board: KnowledgeCollection = {
    Id = "board"
    DisplayName = "Board minutes"
    Description = "What the board decided."
    Sources = [
        KnowledgeCollectionSource.Files [ (file "board" "knowledge/minutes.md" minutesHash).File ]
    ]
    Audience = KnowledgeCollectionAudience.Scope [ "board" ]
}

let private teamDocuments: KnowledgeCollection = {
    Id = "team-documents"
    DisplayName = "Team documents"
    Description = "What the team has uploaded."
    Sources = [ KnowledgeCollectionSource.Uploads "team-documents" ]
    Audience = KnowledgeCollectionAudience.Authenticated
}

let private set: KnowledgeCollectionSet = {
    Collections = [ policies; board; teamDocuments ]
    Files = [
        file "policies" "knowledge/trading.md" tradingHash
        file "policies" "knowledge/risk.md" riskHash
        file "board" "knowledge/minutes.md" minutesHash
    ]
}

let private document
    (id: string)
    (fileName: string)
    (hash: string)
    (version: int)
    (collectionId: string)
    : KnowledgeDocument =
    {
        Id = id
        FileName = fileName
        FileType = "md"
        UploadedAt = DateTimeOffset.UnixEpoch
        UploadedBy = KnowledgeCollection.IngestingPrincipal
        Status = Complete 3
        SizeBytes = 100L
        ChunkCount = 3
        Source = UploadedFile
        ContentHash = Some hash
        Version = version
        Tags = [ KnowledgeCollection.tagOf collectionId ]
    }

/// The deployment-wide container: the current trading policy, the bytes it
/// replaced (still ingested, no longer declared), a risk policy at its second
/// version, and the board's minutes.
let private documents = [
    document "doc-trading" "trading.md" tradingHash 1 "policies"
    document "doc-trading-old" "trading.md" oldTradingHash 1 "policies"
    document "doc-risk" "risk.md" riskHash 2 "policies"
    document "doc-minutes" "minutes.md" minutesHash 1 "board"
]

let private narrator = KnowledgeCitation.readerOf "narrator"

let private resolve (id: string) =
    KnowledgeCitation.resolve set documents narrator id

let private kref (id: string) =
    NarrativeCitation.KnowledgeKind + ":" + id

let private docOf (elements: NarrativeElement list) : NarrativeDocument = {
    Title = "Daily insights"
    Subtitle = None
    Sections = [
        {
            Id = "summary"
            Heading = "Summary"
            Subheading = None
            Elements = elements
        }
    ]
    Provenance = None
    Lang = None
    CanonicalUrl = None
}

let private current = kref "policies/doc-trading@1#1"

/// The gate's reading of each reference: the current passage as its kind
/// resolves it, and nothing else.
let private gateResolve (reference: string) =
    if reference = current then
        GroundingCurrent([ "trading.md" ], None, false)
    else
        GroundingUnresolved

let private check (elements: NarrativeElement list) =
    NarrativeGrounding.check NarrativeGrounding.defaultPolicy gateResolve (docOf elements)

let private reasons (verdict: NarrativeGroundingVerdict) =
    match verdict with
    | Grounded _ -> []
    | Ungrounded offences -> offences |> List.map _.Reason

let private daily =
    GroundedNarrativeDefinition.create
        "daily"
        "Daily insights"
        "trade"
        "narrator"
        "Daily insights"
        "Summarise yesterday's orders."
        [
            {
                Id = "summary"
                Heading = "Summary"
                Guidance = "Orders, and why they moved."
            }
        ]

let private weekly = { daily with Key = "weekly" }

let private chunk (id: string) (score: float) : VectorMatch = {
    ChunkId = id
    Content = "passage " + id
    Score = score
    Scope = Deployment
    Metadata = Map.empty
}

let private fixedPipeline (matches: VectorMatch list) =
    { new IRetrievalPipeline with
        member _.Retrieve _ _ = async.Return matches
        member _.Index _ _ _ = async.Return()
        member _.DeleteByScope _ = async.Return()
    }

let private storageWith (docs: KnowledgeDocument list) =
    let storage = InMemoryBlobStorage() :> IBlobStorage

    saveIndex storage VectorScope.DeploymentContainer docs |> Async.RunSynchronously

    storage

let private runContext () =
    let ctx = DefaultHttpContext()
    AccessContext.stamp ctx.Items narrator
    ctx :> HttpContext

let private toolNames (tools: (AIToolDefinition * (HttpContext -> string -> Async<string>)) list) =
    tools |> List.map (fun (definition, _) -> definition.Name)

let private refusalOf (action: unit -> unit) : string =
    try
        action ()
        failwith "the knowledge reads were not refused"
    with :? KnowledgeCollectionRefusedException as refused ->
        refused.Message

let tests =
    testList "Knowledge citations" [
        testList "a reference resolves" [
            test "a passage of a declared file is current, stated as its file name" {
                Expect.equal (resolve "policies/doc-trading@1#2") (CitableReferenceCurrent([ "trading.md" ], None)) ""
            }

            test "a document moved to a later version is superseded by that version" {
                Expect.equal
                    (resolve "policies/doc-risk@1#0")
                    (CitableReferenceSuperseded(Some(kref "policies/doc-risk@2")))
                    ""
            }

            test "bytes the composition no longer declares are superseded by the file it declares now" {
                Expect.equal
                    (resolve "policies/doc-trading-old@1#0")
                    (CitableReferenceSuperseded(Some(kref "policies/doc-trading@1")))
                    ""
            }

            test "a collection whose audience does not admit the reader is withheld, naming it" {
                Expect.equal
                    (resolve "board/doc-minutes@1#0")
                    (CitableReferenceWithheld(KnowledgeCitation.policyOf "board"))
                    ""

                let boardMember = {
                    KnowledgeCitation.readerOf "chair" with
                        TokenRoles = [ "board" ]
                }

                Expect.equal
                    (KnowledgeCitation.resolve set documents boardMember "board/doc-minutes@1#0")
                    (CitableReferenceCurrent([ "minutes.md" ], None))
                    "a reader the audience admits reads it"
            }

            test "anything else is unresolved" {
                for id in
                    [
                        "policies/doc-trading"
                        "policies/doc-trading@1"
                        "Policies/doc-trading@1#0"
                        "pricing/doc-trading@1#0"
                        "team-documents/doc-trading@1#0"
                        "policies/doc-minutes@1#0"
                        "policies/doc-trading@2#0"
                        "policies/doc-trading@1#3"
                        "policies/doc-unknown@1#0"
                    ] do
                    Expect.equal (resolve id) CitableReferenceUnresolved id
            }

            test "a reference renders and parses back" {
                let parsed = KnowledgeReference.tryParse "policies/doc:with:colons@12#0"

                Expect.equal
                    (parsed |> Option.map KnowledgeReference.render)
                    (Some "policies/doc:with:colons@12#0")
                    "a document id may carry a colon"

                Expect.equal
                    (parsed |> Option.map KnowledgeReference.cite)
                    (Some(kref "policies/doc:with:colons@12#0"))
                    ""
            }

            test "the kind withCollections registers resolves against the deployment's index" {
                let services = ServiceCollection()
                services.AddSingleton<IBlobStorage>(storageWith documents) |> ignore
                register set services |> registerKind |> registerKind |> ignore
                use provider = services.BuildServiceProvider()

                let kinds = provider.GetServices<ICitableReferenceKind>() |> List.ofSeq
                Expect.equal (kinds |> List.map _.Kind) [ NarrativeCitation.KnowledgeKind ] "registered once"

                Expect.equal
                    (kinds.Head.Resolve("team-1", "narrator", "policies/doc-trading@1#0")
                     |> Async.RunSynchronously)
                    (CitableReferenceCurrent([ "trading.md" ], None))
                    ""
            }
        ]

        testList "the gate" [
            test "a passage cited by its rendering grounds, and is recorded as knowledge" {
                match
                    check [
                        Paragraph [
                            Text "Orders fell under "
                            Metric("the trading policy", "trading.md", Some current)
                        ]
                    ]
                with
                | Grounded citations ->
                    Expect.contains
                        citations
                        {
                            ReferenceKind = NarrativeCitation.KnowledgeKind
                            Reference = current
                        }
                        ""
                | Ungrounded offences -> failtestf "refused: %A" offences
            }

            test "a figure whose only citation is knowledge is refused with its own reason" {
                Expect.equal
                    (reasons (check [ Paragraph [ Metric("the desk limit", "250,000", Some current) ] ]))
                    [ KnowledgeGroundsNoFigure current ]
                    ""

                let unresolved = kref "policies/doc-gone@1#0"

                Expect.equal
                    (reasons (check [ Paragraph [ Metric("the desk limit", "250,000", Some unresolved) ] ]))
                    [ KnowledgeGroundsNoFigure unresolved ]
                    "whatever the reference resolves to"

                Expect.stringContains
                    (GroundingOffenceReason.describe (KnowledgeGroundsNoFigure current))
                    "grounds no figure"
                    ""
            }

            test "a chart drawing its values from knowledge is refused" {
                Expect.equal
                    (reasons (check [ Component("bar-chart", Map.ofList [ "factRefs", current ]) ]))
                    [ KnowledgeGroundsNoFigure current ]
                    ""
            }

            test "a passage stated as another name is misstated, not a figure" {
                Expect.equal
                    (reasons (check [ Paragraph [ Metric("the policy", "risk.md", Some current) ] ]))
                    [ MisstatedValue(current, "risk.md", "trading.md") ]
                    ""
            }

            test "the certificate seals a cited passage where it is cited" {
                match
                    NarrativeGrounding.admissionsWith
                        NarrativeGrounding.defaultPolicy
                        gateResolve
                        (fun _ -> None)
                        GroundingCheckOptions.none
                        (docOf [ Paragraph [ Metric("the trading policy", "trading.md", Some current) ] ])
                with
                | Ok admissions ->
                    Expect.equal
                        (admissions |> List.map (fun a -> a.Kind, a.Reference))
                        [ NarrativeCitation.KnowledgeKind, current ]
                        ""
                | Error offences -> failtestf "refused: %A" offences
            }
        ]

        testList "the run" [
            let reads = {
                Reads = Map.ofList [ "daily", [ "policies" ] ]
            }

            let deps = {
                Set = set
                Storage = Some(storageWith documents)
                Pipeline = Some(fixedPipeline [])
            }

            let source = KnowledgeReadsToolSource(reads, deps) :> IGroundedNarrativeToolSource

            test "a narrative that reads knowledge is given the knowledge tool and its rule" {
                let tools = source.ToolsFor daily
                Expect.equal (toolNames tools) [ KnowledgeToolName ] ""

                Expect.stringContains
                    (systemPrompt daily (toolNames tools))
                    (knowledgeRule KnowledgeToolName)
                    "the instruction says a passage is never a figure"
            }

            test "a narrative with no knowledge reads behaves as before" {
                Expect.isEmpty (source.ToolsFor weekly) "no tool"

                let before = [ "query_facts" ]
                let after = before @ toolNames (source.ToolsFor weekly)

                Expect.equal
                    (systemPrompt weekly after)
                    (systemPrompt weekly before)
                    "the same instruction, byte for byte"

                Expect.isFalse
                    ((systemPrompt weekly after).Contains KnowledgeToolName)
                    "the instruction names no knowledge tool"
            }

            test "only collections with declared files are read" {
                let uploadsOnly =
                    KnowledgeReadsToolSource(
                        {
                            Reads = Map.ofList [ "daily", [ "team-documents"; "pricing" ] ]
                        },
                        deps
                    )
                    :> IGroundedNarrativeToolSource

                Expect.isEmpty (uploadsOnly.ToolsFor daily) ""
            }

            test "the tool returns passages of declared documents, each with the reference that resolves" {
                let matches = [
                    chunk "doc-trading:chunk:1" 0.9
                    chunk "doc-trading-old:chunk:0" 0.95
                    chunk "loose:chunk:0" 0.8
                ]

                let execute =
                    KnowledgeReadsTool.execute
                        {
                            deps with
                                Pipeline = Some(fixedPipeline matches)
                        }
                        [ policies ]

                let answer =
                    execute (runContext ()) """{"query":"desk limit"}""" |> Async.RunSynchronously

                use parsed = JsonDocument.Parse answer

                let passages =
                    parsed.RootElement.GetProperty("passages").EnumerateArray()
                    |> Seq.map (fun p -> p.GetProperty("reference").GetString(), p.GetProperty("citation").GetString())
                    |> List.ofSeq

                Expect.equal
                    passages
                    [ current, "trading.md" ]
                    "the superseded bytes and the loose chunk are not offered"

                Expect.equal
                    (KnowledgeCitation.resolve
                        set
                        documents
                        narrator
                        (current.Substring(NarrativeCitation.KnowledgeKind.Length + 1)))
                    (CitableReferenceCurrent([ "trading.md" ], None))
                    "the reference the tool returned resolves current"

                let missing = execute (runContext ()) "{}" |> Async.RunSynchronously

                Expect.stringContains missing "query" "a call without a query is told so"
            }
        ]

        testList "the reads" [
            let narratives = [
                daily
                weekly
                {
                    daily with
                        Key = "emailed"
                        Surface = FactEmail
                }
            ]

            let problems (reads: (string * string list) list) =
                KnowledgeReads.problems { Reads = Map.ofList reads } set.Collections narratives

            test "a narrative reading a declared files collection its surface admits is honoured" {
                Expect.isEmpty (problems [ "daily", [ "policies" ] ]) ""
            }

            test "a read no host could honour is refused, one refusal per fault" {
                let refused =
                    problems [
                        "missing", [ "policies" ]
                        "daily", [ "pricing"; "team-documents"; "board" ]
                        "weekly", [ "policies"; "policies" ]
                        "emailed", [ "policies" ]
                    ]

                for expected in
                    [
                        "'missing', which the application does not register"
                        "'pricing', which the composition does not declare"
                        "'team-documents', which declares no files"
                        "'board' does not admit"
                        "names knowledge collection 'policies' twice"
                        "FactEmail, which the audience of knowledge collection 'policies' does not admit"
                    ] do
                    Expect.exists refused (fun r -> r.Contains expected) expected

                Expect.hasLength refused 6 "one refusal per fault"
            }

            test "an audience admits the surfaces its readers reach" {
                Expect.isTrue (KnowledgeReads.admitsSurface KnowledgeCollectionAudience.Public FactEmail) ""

                Expect.isTrue
                    (KnowledgeReads.admitsSurface KnowledgeCollectionAudience.Authenticated FactTeamPublication)
                    ""

                Expect.isFalse (KnowledgeReads.admitsSurface KnowledgeCollectionAudience.Authenticated FactExport) ""

                Expect.isFalse
                    (KnowledgeReads.admitsSurface
                        (KnowledgeCollectionAudience.Client "client-1")
                        FactNarrativePublication)
                    ""
            }

            test "the start is refused on a read no host could honour, and empty reads register nothing" {
                let services = ServiceCollection()
                let registry = GroundedNarrativeRegistry()
                registry.Register daily |> ignore
                services.AddSingleton<GroundedNarrativeRegistry>(registry) |> ignore
                services.AddSingleton<KnowledgeCollectionSet>(set) |> ignore
                registerReads "daily" [ "pricing" ] services |> ignore
                use provider = services.BuildServiceProvider()

                let refusal =
                    refusalOf (fun () ->
                        for hosted in provider.GetServices<IHostedService>() do
                            hosted.StartAsync(CancellationToken.None).GetAwaiter().GetResult())

                Expect.stringContains refusal "'pricing'" ""

                let untouched = ServiceCollection()
                registerReads "daily" [] untouched |> ignore
                Expect.equal untouched.Count 0 "no reads, no registration"
            }

            test "a later read of one narrative replaces its own and keeps another's" {
                let services = ServiceCollection()

                services
                |> registerReads "daily" [ "board" ]
                |> registerReads "weekly" [ "policies" ]
                |> registerReads "daily" [ "policies" ]
                |> ignore

                use provider = services.BuildServiceProvider()

                Expect.equal
                    (provider.GetRequiredService<NarrativeKnowledgeReads>().Reads)
                    (Map.ofList [ "daily", [ "policies" ]; "weekly", [ "policies" ] ])
                    ""

                Expect.hasLength (provider.GetServices<IGroundedNarrativeToolSource>() |> List.ofSeq) 1 "one source"
            }
        ]
    ]