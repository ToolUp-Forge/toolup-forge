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
open ToolUp.Platform.Scope.StorageScopeResolver
open ToolUp.Facts
open ToolUp.RAG.IngestionTypes
open ToolUp.AI.GroundedNarrativeRun
open ToolUp.KnowledgeBase.Server.KnowledgeCollections
open ToolUp.KnowledgeBase.Server.KnowledgeCitableReference
open SharedTypes
open KnowledgeBase.ServerIndexStorage
open ToolUp.Platform.Tests.Contracts
open ToolUp.Platform.Tests.Contracts.InMemoryBlobStorage
open ToolUp.Platform.Testing

module Doors = ToolUp.Platform.Tests.InProcess.CitationDoorFixtures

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

/// The team a narrative runs in, and the storage scope its users' uploads
/// are written to.
let private teamId = "team-1"

let private teamStorage = StorageScope.ofKey true (ScopeKey.Team(TeamId teamId))

let private calendarHash = hex 'e'
let private notesHash = hex 'f'
let private firstNotesHash = hex '9'

let private uploaded (id: string) (fileName: string) (hash: string) (version: int) : KnowledgeDocument = {
    document id fileName hash version teamDocuments.Id with
        UploadedBy = "analyst"
        Tags = []
}

/// The team's own container: a trading calendar, call notes at their second
/// version, an upload that recorded no hash, a note and a failed upload.
let private uploads = [
    uploaded "up-calendar" "calendar.md" calendarHash 1
    uploaded "up-notes" "call-notes.md" notesHash 2
    {
        uploaded "up-unpinned" "loose.md" (hex '1') 1 with
            ContentHash = None
    }
    {
        uploaded "up-note" "Desk note" (hex '2') 1 with
            Source =
                Note {
                    Title = "Desk note"
                    Author = "analyst"
                    CreatedAt = DateTimeOffset.UnixEpoch
                    LastEditedAt = None
                }
    }
    {
        uploaded "up-failed" "broken.md" (hex '3') 1 with
            Status = Failed "unreadable"
    }
]

/// A passage of an uploaded document, pinned by the hash its citation records.
let private pinned (documentId: string) (version: int) (hash: string) (locator: int) =
    sprintf "%s/%s@%d~%s#%d" teamDocuments.Id documentId version hash locator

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

/// The deployment's index, and `docs` in the container of `scope`.
let private storageWithUploads (scope: StorageScope) (docs: KnowledgeDocument list) =
    let storage = storageWith documents
    saveIndex storage scope.Container docs |> Async.RunSynchronously
    storage

/// What the registered kind resolves `id` to for a narrative run in `scopeId`.
let private resolveIn (collections: KnowledgeCollectionSet) (storage: IBlobStorage) (scopeId: string) (id: string) =
    (KnowledgeCitableReferenceKind(collections, Some storage) :> ICitableReferenceKind).Resolve(scopeId, "narrator", id)
    |> Async.RunSynchronously

let private resolveUploaded (id: string) =
    resolveIn set (storageWithUploads teamStorage uploads) teamId id

/// A pipeline that answers `matches` and records what it was asked, and as whom.
let private recordingPipeline (matches: VectorMatch list) =
    let asked = ResizeArray<RetrievalRequest * AccessContext>()

    { new IRetrievalPipeline with
        member _.Retrieve request access =
            asked.Add((request, access))
            async.Return matches

        member _.Index _ _ _ = async.Return()
        member _.DeleteByScope _ = async.Return()
    },
    asked

let private runContext () =
    let ctx = DefaultHttpContext()
    AccessContext.stamp ctx.Items narrator
    ctx :> HttpContext

/// The request context a narrative run in the team carries, as the run stamps
/// it: its principal, a member of the team, and the team's storage scope.
let private teamRunContext () =
    let ctx = DefaultHttpContext()

    AccessContext.stamp ctx.Items {
        AccessContext.carrying "narrative run" (TeamMember("narrator", teamId)) with
            StorageScope = Some teamStorage
    }

    ctx :> HttpContext

let private passagesOf (answer: string) =
    use parsed = JsonDocument.Parse answer

    parsed.RootElement.GetProperty("passages").EnumerateArray()
    |> Seq.map (fun p -> p.GetProperty("reference").GetString(), p.GetProperty("citation").GetString())
    |> List.ofSeq

let private toolNames (tools: (AIToolDefinition * (HttpContext -> string -> Async<string>)) list) =
    tools |> List.map (fun (definition, _) -> definition.Name)

let private refusalOf (action: unit -> unit) : string =
    try
        action ()
        failwith "the knowledge reads were not refused"
    with :? KnowledgeCollectionRefusedException as refused ->
        refused.Message

/// The `knowledge` kind over the deployment's index and the team's uploads,
/// for the contract pack: a declared passage and a pinned upload are current
/// for the narrator, the board's minutes withheld from it, and the team's
/// upload is not current in another team.
let private kindHarness () : ICitableReferenceKindContract.CitableReferenceKindHarness =
    let calendar = pinned "up-calendar" 1 calendarHash 1

    {
        Kind = KnowledgeCitableReferenceKind(set, Some(storageWithUploads teamStorage uploads))
        ScopeId = teamId
        Principal = "narrator"
        Current = [ "policies/doc-trading@1#2"; calendar ]
        Withheld = [ "board/doc-minutes@1#0" ]
        Unresolved = [
            "policies/doc-unknown@1#0"
            "policies/doc-trading@1#3"
            "pricing/doc-trading@1#0"
            pinned "up-gone" 1 calendarHash 0
            "not a reference"
        ]
        NotHeldIn = [ "team-2", calendar ]
    }

/// The fact tier's citation gate with the `knowledge` kind over the
/// deployment's collections registered, and the scope its doors judge in.
let private doorGate () =
    Doors.factTierGate (Doors.presetFacts Map.empty) [
        KnowledgeCitableReferenceKind(set, Some(storageWith documents)) :> ICitableReferenceKind
    ]

let private doorScope =
    ScopeResolution.ofStorageScope {
        ScopeId = teamId
        Container = "team-" + teamId
        Persist = true
    }

/// A passage the narrator may read, and one withheld from it.
let private readable = "policies/doc-trading@1#1"
let private withheld = "board/doc-minutes@1#0"

/// The `_factRefs` metadata of the chunks a commit enqueued.
let private stamped (committed: Result<string option list, string>) =
    match committed with
    | Ok chunks -> chunks |> List.choose id |> List.distinct
    | Error reason -> failtestf "the commit was refused: %s" reason

/// The citation gate's laws over the fact tier's gate: a readable passage
/// and a disclosable Fact admit, the board's minutes and a denied Fact are
/// withheld, and the kinds this gate composes no resolver for are not judged.
let private gateHarness () : ICitationDisclosureGateContract.CitationDisclosureGateHarness = {
    Gate =
        Doors.factTierGate
            (Doors.presetFacts (Map.ofList [ "f-ok", FactDisclosable; "f-secret", FactNotDisclosable "Internal" ]))
            [
                KnowledgeCitableReferenceKind(set, Some(storageWith documents)) :> ICitableReferenceKind
            ]
    Scope = doorScope
    Principal = "narrator"
    Surface = FactRetrieval
    Disclosable = [
        NarrativeFacts.CitationRef.Fact "f-ok"
        NarrativeFacts.CitationRef.Knowledge readable
    ]
    Withheld = [
        NarrativeFacts.CitationRef.Fact "f-secret"
        NarrativeFacts.CitationRef.Knowledge withheld
    ]
    Unjudged = [
        NarrativeFacts.CitationRef.Calc "margin"
        NarrativeFacts.CitationRef.Forecast "weekly"
        NarrativeFacts.CitationRef.ModelledFact "mf-1"
        NarrativeFacts.CitationRef.View "trading/revenue"
        NarrativeFacts.CitationRef.Session("sess-1", "c0ffee")
    ]
}

// ── a passage cited on a publication page ────────────────────────────

/// The reader role two publishing scopes' publications both name.
let private boardReaders = "board-readers"

/// The second publishing scope, whose publication names the same role.
let private otherScope = "team-2"

/// The `knowledge` kind as `withCollections` registers it, over the
/// deployment's index, while the request in flight is `reader`'s, with
/// `named` the publication readers `withCitedTo` names for the trading
/// policies.
let private publishedKind (reader: AccessContext) (named: PublicationReaderGrant list) : ICitableReferenceKind =
    let services = ServiceCollection()
    let ctx = DefaultHttpContext()
    AccessContext.stamp ctx.Items reader

    services.AddSingleton<IHttpContextAccessor>(
        { new IHttpContextAccessor with
            member _.HttpContext
                with get () = ctx :> HttpContext
                and set _ = ()
        }
    )
    |> ignore

    services.AddSingleton<KnowledgeCollectionSet>(set) |> ignore
    services.AddSingleton<IBlobStorage>(storageWith documents) |> ignore
    registerKind services |> ignore

    if not named.IsEmpty then
        registerCitedTo policies.Id named services |> ignore

    services.BuildServiceProvider().GetRequiredService<ICitableReferenceKind>()

/// The wording a read with no reader's locale is worded in.
let private wording: NarrativeNoteWording = {
    Translations = DeploymentTranslations.sdk.Translations
    Locale = I18nDefaults.defaultFallback
    Fallback = I18nDefaults.defaultFallback
}

/// The references withheld when `reader` reads, on the publication page of
/// `scope` whose readers are `readers`, the latest narrative of a run that
/// cites a passage of the trading policies, judged by the fact tier's
/// citation gate over `kind`.
let private withheldOnPage
    (scope: string)
    (readers: string list)
    (kind: ICitableReferenceKind)
    (reader: AccessContext)
    =
    async {
        let store = InMemoryNarrativeStore() :> INarrativeStore

        let! _ =
            store.PublishTagged(
                scope,
                "trade",
                None,
                docOf [ Paragraph [ Metric("the trading policy", "trading.md", Some current) ] ],
                [ "run:daily" ]
            )

        let gate = Doors.factTierGate (Doors.presetFacts Map.empty) [ kind ]

        let publishing =
            ScopeResolution.ofStorageScope {
                ScopeId = scope
                Container = "team-" + scope
                Persist = true
            }

        match!
            ToolUp.PublicRendering.PublicationRead.latestNarrative
                wording
                store
                (Some(gate, Some publishing))
                None
                {
                    Readers = readers
                    PublishingScope = scope
                }
                "insights/latest"
                "run:daily"
                reader
        with
        | ToolUp.PublicRendering.PublicationNarrative.Served(_, _, withheld) -> return withheld |> List.map fst
        | other -> return failtestf "the page was not served: %A" other
    }

/// A reader the host admits only as a publication's reader, holding
/// `roles` from its identity provider and `grants` in the platform.
let private readerOnly (roles: string list) (grants: PublicationReaderGrant list) : AccessContext = {
    AccessContexts.forSubject (AuthenticatedUser "rhea") with
        TokenRoles = roles
        PublicationGrants = grants
        Admission = ToolUp.Platform.Auth.PrincipalAdmission.PublicationReader
}

/// An application user who also holds the reader role.
let private appUserReader: AccessContext = {
    AccessContexts.forSubject (TeamMember("gina", teamId)) with
        TokenRoles = [ boardReaders ]
}

let private grantOf (scope: string) (role: string) : PublicationReaderGrant = { PublishingScope = scope; Role = role }

let tests =
    testList "Knowledge citations" [

        ICitationDisclosureGateContract.tests "FactNarrativeGroundingGate" gateHarness

        testList "the doors past publication" [
            testCaseAsync "a passage the narrator may read commits, and its chunk is retrieved"
            <| async {
                let gate = doorGate ()

                let! committed =
                    Doors.commit
                        (Doors.kbDeps (Some gate) doorScope "narrator")
                        (Doors.stating "trading.md" (kref readable))

                let refs = stamped committed

                Expect.equal
                    (refs |> List.collect NarrativeFacts.CitationRef.decodeMetadata)
                    [ Ok(NarrativeFacts.CitationRef.Knowledge readable) ]
                    "the chunk carries the citation"

                let! retrieved =
                    Doors.retrieve None (Some gate) doorScope "narrator" [ "narrative", Some refs.Head; "plain", None ]

                Expect.equal retrieved [ "narrative"; "plain" ] "the chunk citing a readable passage is retrieved"
            }

            testCaseAsync "a passage withheld from the narrator is refused commit, and its chunk is not retrieved"
            <| async {
                let gate = doorGate ()

                let! committed =
                    Doors.commit
                        (Doors.kbDeps (Some gate) doorScope "narrator")
                        (Doors.stating "minutes.md" (kref withheld))

                match committed with
                | Error reason -> Expect.stringContains reason (kref withheld) "the refusal names the passage"
                | Ok _ -> failtest "a withheld passage was committed"

                let metadata =
                    NarrativeFacts.CitationRef.encodeMetadata [ NarrativeFacts.CitationRef.Knowledge withheld ]

                let! retrieved =
                    Doors.retrieve None (Some gate) doorScope "narrator" [ "narrative", Some metadata; "plain", None ]

                Expect.equal retrieved [ "plain" ] "the chunk citing it is dropped"
            }

            testCaseAsync "with no citation gate composed, a passage fails closed at both doors"
            <| async {
                let! committed =
                    Doors.commit (Doors.kbDeps None doorScope "narrator") (Doors.stating "trading.md" (kref readable))

                Expect.isError committed "no resolver for the kind is composed"

                let metadata =
                    NarrativeFacts.CitationRef.encodeMetadata [ NarrativeFacts.CitationRef.Knowledge readable ]

                let! retrieved = Doors.retrieve None None doorScope "narrator" [ "narrative", Some metadata ]
                Expect.isEmpty retrieved "the chunk is dropped"
            }
        ]
        ICitableReferenceKindContract.tests "KnowledgeCitableReferenceKind" kindHarness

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

            test "a citation of a file replaced at a restart is superseded by the document that replaced it" {
                use dir = TempDir.create "citations"
                let storage = InMemoryBlobStorage() :> IBlobStorage
                let path = IO.Path.Combine(dir.Path, "trading.txt")

                // One start: the file is written, declared and ingested.
                let start (text: string) =
                    let bytes = Text.Encoding.UTF8.GetBytes text
                    IO.File.WriteAllBytes(path, bytes)

                    let hash =
                        Convert.ToHexString(Security.Cryptography.SHA256.HashData bytes).ToLowerInvariant()

                    let verified = {
                        file "policies" "trading.txt" hash with
                            Path = path
                    }

                    let declared: KnowledgeCollectionSet = {
                        Collections = [
                            {
                                policies with
                                    Sources = [ KnowledgeCollectionSource.Files [ verified.File ] ]
                            }
                        ]
                        Files = [ verified ]
                    }

                    let services = ServiceCollection()
                    services.AddSingleton<IBlobStorage>(storage) |> ignore

                    services.AddSingleton<INotificationChannel>(
                        ToolUp.Platform.Config.NotificationChannel.InMemoryNotificationChannel None
                    )
                    |> ignore

                    services.AddSingleton<IngestionQueue>(IngestionQueue()) |> ignore
                    register declared services |> ignore
                    use provider = services.BuildServiceProvider()

                    for hosted in provider.GetServices<IHostedService>() do
                        hosted.StartAsync(CancellationToken.None).GetAwaiter().GetResult()

                    let ingested () =
                        KnowledgeCitation.documentsIn storage
                        |> Async.RunSynchronously
                        |> List.find (fun d -> d.ContentHash = Some hash)

                    // The extraction stamps the chunk count off the start's path.
                    let deadline = DateTime.UtcNow.AddSeconds 30.0

                    while (ingested ()).ChunkCount = 0 && DateTime.UtcNow < deadline do
                        Thread.Sleep 20

                    declared, (ingested ()).Id

                let before, replaced = start "The desk limit is five million."
                let citation = sprintf "policies/%s@1#0" replaced

                Expect.equal
                    (resolveIn before storage teamId citation)
                    (CitableReferenceCurrent([ "trading.txt" ], None))
                    "current while the composition declares the bytes"

                let after, current = start "The desk limit is nine million."

                Expect.equal
                    (resolveIn after storage teamId citation)
                    (CitableReferenceSuperseded(Some(kref (sprintf "policies/%s@1" current))))
                    "superseded once it declares others, naming the document that holds them"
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

            test "only collections the composition declares are read" {
                let undeclared =
                    KnowledgeReadsToolSource(
                        {
                            Reads = Map.ofList [ "daily", [ "pricing" ] ]
                        },
                        deps
                    )
                    :> IGroundedNarrativeToolSource

                Expect.isEmpty (undeclared.ToolsFor daily) ""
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

        testList "an uploaded document" [
            let calendar = pinned "up-calendar" 1 calendarHash 1

            test "a passage is current while the document holds the bytes its citation pins" {
                Expect.equal (resolveUploaded calendar) (CitableReferenceCurrent([ "calendar.md" ], None)) ""
            }

            test "a document replaced by a later version is superseded by that version and its bytes" {
                Expect.equal
                    (resolveUploaded (pinned "up-notes" 1 firstNotesHash 0))
                    (CitableReferenceSuperseded(Some(kref (sprintf "team-documents/up-notes@2~%s" notesHash))))
                    ""
            }

            test "a removed document, other bytes, and anything the upload did not pin do not resolve" {
                for id in
                    [
                        pinned "up-gone" 1 calendarHash 0
                        pinned "up-calendar" 1 notesHash 0
                        pinned "up-calendar" 2 calendarHash 0
                        pinned "up-calendar" 1 calendarHash 3
                        "team-documents/up-calendar@1#0"
                        pinned "up-unpinned" 1 (hex '1') 0
                        pinned "up-note" 1 (hex '2') 0
                        pinned "up-failed" 1 (hex '3') 0
                        sprintf "policies/doc-trading@1~%s#1" tradingHash
                        pinned "up-calendar" 1 (calendarHash.ToUpperInvariant()) 0
                        pinned "up-calendar" 1 (calendarHash.Substring 1) 0
                        (pinned "up-calendar" 1 calendarHash 0).Replace("team-documents/", "pricing/")
                    ] do
                    Expect.equal (resolveUploaded id) CitableReferenceUnresolved id
            }

            test "only the uploads of the scope the narrative runs in are read" {
                let storage = storageWithUploads teamStorage uploads

                Expect.equal (resolveIn set storage "team-2" calendar) CitableReferenceUnresolved "another team"

                let userStorage = StorageScope.ofKey true (ScopeKey.User(UserId "analyst-7"))

                Expect.equal
                    (resolveIn set (storageWithUploads userStorage uploads) "analyst-7" calendar)
                    (CitableReferenceCurrent([ "calendar.md" ], None))
                    "a user's own scope"
            }

            test "a reader the collection's audience does not admit is withheld, naming the collection" {
                let confined = {
                    set with
                        Collections = [
                            policies
                            {
                                teamDocuments with
                                    Audience = KnowledgeCollectionAudience.Scope [ "board" ]
                            }
                        ]
                }

                Expect.equal
                    (resolveIn confined (storageWithUploads teamStorage uploads) teamId calendar)
                    (CitableReferenceWithheld(KnowledgeCitation.policyOf teamDocuments.Id))
                    ""
            }

            test "a narrative that reads the uploads collection is given the knowledge tool" {
                let source =
                    KnowledgeReadsToolSource(
                        {
                            Reads = Map.ofList [ "daily", [ teamDocuments.Id ] ]
                        },
                        {
                            Set = set
                            Storage = Some(storageWithUploads teamStorage uploads)
                            Pipeline = Some(fixedPipeline [])
                        }
                    )
                    :> IGroundedNarrativeToolSource

                Expect.equal (toolNames (source.ToolsFor daily)) [ KnowledgeToolName ] ""
            }

            test "the tool returns passages of the run's own uploads, each pinned by the hash that resolves" {
                let pipeline, asked =
                    recordingPipeline [
                        {
                            chunk "up-calendar:chunk:1" 0.9 with
                                Scope = Team teamId
                        }
                        {
                            chunk "up-unpinned:chunk:0" 0.95 with
                                Scope = Team teamId
                        }
                        {
                            chunk "up-note:chunk:0" 0.85 with
                                Scope = Team teamId
                        }
                        {
                            chunk "elsewhere:chunk:0" 0.8 with
                                Scope = Team teamId
                        }
                    ]

                let storage = storageWithUploads teamStorage uploads

                let answer =
                    KnowledgeReadsTool.execute
                        {
                            Set = set
                            Storage = Some storage
                            Pipeline = Some pipeline
                        }
                        [ teamDocuments ]
                        (teamRunContext ())
                        """{"query":"campaign"}"""
                    |> Async.RunSynchronously

                Expect.equal
                    (passagesOf answer)
                    [ kref calendar, "calendar.md" ]
                    "an upload that pins nothing, a note and a loose chunk are not offered"

                Expect.equal
                    (asked
                     |> Seq.map (fun (request, access) -> request.Scopes, access.TeamId)
                     |> List.ofSeq)
                    [ [ Team teamId ], Some teamId ]
                    "the run's own scope is read, as a member of its team"

                Expect.equal
                    (resolveIn set storage teamId calendar)
                    (CitableReferenceCurrent([ "calendar.md" ], None))
                    "the reference the tool returned resolves current"
            }

            test "the tool offers nothing a reader outside the audience may not see" {
                let confined = {
                    teamDocuments with
                        Audience = KnowledgeCollectionAudience.Scope [ "board" ]
                }

                let pipeline, asked =
                    recordingPipeline [
                        {
                            chunk "up-calendar:chunk:1" 0.9 with
                                Scope = Team teamId
                        }
                    ]

                let answer =
                    KnowledgeReadsTool.execute
                        {
                            Set = { set with Collections = [ confined ] }
                            Storage = Some(storageWithUploads teamStorage uploads)
                            Pipeline = Some pipeline
                        }
                        [ confined ]
                        (teamRunContext ())
                        """{"query":"campaign"}"""
                    |> Async.RunSynchronously

                Expect.isEmpty (passagesOf answer) "no passage"
                Expect.isEmpty asked "nothing is retrieved"
            }

            test "an empty uploads collection publishes as before" {
                let answer =
                    KnowledgeReadsTool.execute
                        {
                            Set = set
                            Storage = Some(storageWith documents)
                            Pipeline = Some(fixedPipeline [])
                        }
                        [ teamDocuments ]
                        (teamRunContext ())
                        """{"query":"campaign"}"""
                    |> Async.RunSynchronously

                Expect.isEmpty (passagesOf answer) "nothing to cite"

                match check [ Paragraph [ Text "Orders held steady." ] ] with
                | Grounded citations -> Expect.isEmpty citations "a narrative citing no passage grounds as before"
                | Ungrounded offences -> failtestf "refused: %A" offences
            }

            test "a number grounded in an uploaded passage is still refused" {
                let cited = kref calendar

                let resolveUpload (reference: string) =
                    if reference = cited then
                        GroundingCurrent([ "calendar.md" ], None, false)
                    else
                        GroundingUnresolved

                let verdict =
                    NarrativeGrounding.check
                        NarrativeGrounding.defaultPolicy
                        resolveUpload
                        (docOf [ Paragraph [ Metric("the campaign uplift", "12%", Some cited) ] ])

                Expect.equal (reasons verdict) [ KnowledgeGroundsNoFigure cited ] ""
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

            test "a narrative reading the uploads collection its surface admits is honoured" {
                Expect.isEmpty (problems [ "daily", [ "policies"; "team-documents" ] ]) ""
            }

            test "a read no host could honour is refused, one refusal per fault" {
                let refused =
                    problems [
                        "missing", [ "policies" ]
                        "daily", [ "pricing"; "team-documents"; "board" ]
                        "weekly", [ "policies"; "policies" ]
                        "emailed", [ "policies"; "team-documents" ]
                    ]

                for expected in
                    [
                        "'missing', which the application does not register"
                        "'pricing', which the composition does not declare"
                        "'board' does not admit"
                        "names knowledge collection 'policies' twice"
                        "FactEmail, which the audience of knowledge collection 'policies' does not admit"
                        "FactEmail, which the audience of knowledge collection 'team-documents' does not admit"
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

        testList "a passage cited on a publication page" [
            testCaseAsync "a reader admitted only by the publication is not shown a passage nobody named it for"
            <| async {
                let reader = readerOnly [ boardReaders ] []
                let! withheld = withheldOnPage teamId [ boardReaders ] (publishedKind reader []) reader
                Expect.equal withheld [ current ] "the authenticated collection's passage is withheld"
            }

            testCaseAsync "an application user who also reads the publication is shown it, as at every other door"
            <| async {
                let! withheld = withheldOnPage teamId [ boardReaders ] (publishedKind appUserReader []) appUserReader

                Expect.isEmpty withheld "a user of the application is judged by the collection's audience"
            }

            testCaseAsync "named for the page's scope and role, the reader holding it is shown the passage"
            <| async {
                let named = [ grantOf teamId boardReaders ]

                for label, reader in
                    [
                        "the role from the identity provider", readerOnly [ boardReaders ] []
                        "the role granted for the scope", readerOnly [] [ grantOf teamId boardReaders ]
                    ] do
                    let! withheld = withheldOnPage teamId [ boardReaders ] (publishedKind reader named) reader
                    Expect.isEmpty withheld label
            }

            testCaseAsync
                "one role over two publishing scopes: named for one, the other scope's readers are not shown it"
            <| async {
                // The worked case: both scopes' publications name the role, and the
                // collection's owner named it for the first. A reader of the second
                // holding the role, by either route, is not shown the passage.
                let named = [ grantOf teamId boardReaders ]

                for label, reader in
                    [
                        "the role from the identity provider", readerOnly [ boardReaders ] []
                        "the role granted for the other scope", readerOnly [] [ grantOf otherScope boardReaders ]
                    ] do
                    let! withheld = withheldOnPage otherScope [ boardReaders ] (publishedKind reader named) reader
                    Expect.equal withheld [ current ] label

                // The falsifier: the same reader on the named scope's page is shown it.
                let reader = readerOnly [ boardReaders ] []
                let! onNamed = withheldOnPage teamId [ boardReaders ] (publishedKind reader named) reader
                Expect.isEmpty onNamed "on the scope the collection names, the role admits"
            }

            testCaseAsync "a role named in another case, or one the reader does not hold, admits nobody"
            <| async {
                let reader = readerOnly [ boardReaders ] []

                for label, named in
                    [
                        "another case", [ grantOf teamId "Board-Readers" ]
                        "a role no page of the reader's uses", [ grantOf teamId "auditors" ]
                    ] do
                    let! withheld = withheldOnPage teamId [ boardReaders ] (publishedKind reader named) reader
                    Expect.equal withheld [ current ] label
            }

            test "a kind built by hand judges a reader admitted only by the publication as well" {
                let reader = readerOnly [ boardReaders ] []
                let ctx = DefaultHttpContext()
                AccessContext.stamp ctx.Items reader
                let accessor = HttpContextAccessor()
                accessor.HttpContext <- ctx

                try
                    let kind =
                        KnowledgeCitableReferenceKind(set, Some(storageWith documents)) :> ICitableReferenceKind

                    let withheld =
                        withheldOnPage teamId [ boardReaders ] kind reader |> Async.RunSynchronously

                    Expect.equal withheld [ current ] "no readers are named, so the passage is withheld"
                finally
                    accessor.HttpContext <- null
            }

            test "naming a reader admits it to no retrieval from the collection" {
                let reader = readerOnly [ boardReaders ] [ grantOf teamId boardReaders ]

                Expect.isFalse
                    (KnowledgeCollection.admits reader KnowledgeCollectionAudience.Authenticated)
                    "the collection's audience still refuses a reader admitted only by a publication"

                Expect.isTrue
                    (KnowledgeCollection.admits appUserReader KnowledgeCollectionAudience.Authenticated)
                    "the falsifier: a user of the application is admitted"
            }

            test "readers no host could honour refuse the start, one refusal per fault" {
                let scoped = {
                    policies with
                        Id = "scoped"
                        Audience = KnowledgeCollectionAudience.Scope [ "analyst" ]
                }

                let collections = {
                    set with
                        Collections = scoped :: set.Collections
                }

                let services = ServiceCollection()
                services.AddSingleton<KnowledgeCollectionSet>(collections) |> ignore

                services
                |> registerCitedTo "pricing" [ grantOf teamId boardReaders ]
                |> registerCitedTo "scoped" [ grantOf teamId boardReaders ]
                |> registerCitedTo teamDocuments.Id [ grantOf teamId boardReaders ]
                |> registerCitedTo policies.Id [
                    grantOf teamId boardReaders
                    grantOf teamId boardReaders
                    grantOf teamId "board readers"
                    grantOf "team:1" boardReaders
                ]
                |> ignore

                use provider = services.BuildServiceProvider()

                let refusal =
                    refusalOf (fun () ->
                        for hosted in provider.GetServices<IHostedService>() do
                            hosted.StartAsync(CancellationToken.None).GetAwaiter().GetResult())

                for expected in
                    [
                        "'pricing', which the composition does not declare"
                        "'scoped' names publication readers beside the audience"
                        "'team-documents' names publication readers and holds the users' uploads"
                        "names the reader 'board-readers' of 'team-1' twice"
                        "names the reader 'board readers' of 'team-1', which is not a name"
                        "names the reader 'board-readers' of 'team:1', which is not a name"
                    ] do
                    Expect.stringContains refusal expected expected

                let untouched = ServiceCollection()
                registerCitedTo policies.Id [] untouched |> ignore
                Expect.equal untouched.Count 0 "no readers, no registration"
            }
        ]
    ]