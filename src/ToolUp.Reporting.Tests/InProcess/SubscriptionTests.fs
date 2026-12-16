// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

module ToolUp.Reporting.Tests.SubscriptionTests

open System
open System.Text
open Expecto
open ToolUp.Platform
open ToolUp.Reporting
open ToolUp.Reporting.Tests.Fakes
open ToolUp.Platform.Infra
open ToolUp.Platform.Config
open ToolUp.Platform.Jobs
open ToolUp.Platform.Compose

/// The wording a read with no reader's locale is worded in: the SDK's seed in
/// its default locale.
let private defaultWording: NarrativeNoteWording = {
    Translations = DeploymentTranslations.sdk.Translations
    Locale = I18nDefaults.defaultFallback
    Fallback = I18nDefaults.defaultFallback
}

// ─── Scheduled report subscriptions ──────────────────────────────────
//
// The four behaviours a subscription promises — cron
// round-trip, render + deliver, retry on failure, scope isolation —
// plus the compose diagnostic and the producer registry's refusals.
//
// Everything below runs against the SHIPPED store (blob-backed, over
// `ToolUp.Platform.Testing`'s in-memory `IBlobStorage`) and the SHIPPED
// `DataObjectStore`. Only the two seams with a network behind them (the
// sink, the address book) and the scheduler are doubles.

let private scopeA = "team-alpha"
let private scopeB = "team-beta"

let private templateId = "quarterly"

let private template: ReportTemplate = {
    Id = templateId
    DisplayName = "Quarterly summary"
    Format = Markdown
    Body = Encoding.UTF8.GetBytes "# {{title}}\n\nRevenue: {{revenue}}\n"
    Placeholders = [
        {
            Key = "title"
            DisplayName = "Title"
            Kind = Text
            Required = true
        }
        {
            Key = "revenue"
            DisplayName = "Revenue"
            Kind = Text
            Required = true
        }
    ]
    Version = 1
}

let private quarterParameter: ReportParameterSchema = {
    Key = "quarter"
    DisplayName = "Quarter"
    Kind = ChoiceParameter [ "Q1"; "Q2"; "Q3"; "Q4" ]
    Required = true
}

/// A producer that resolves its parameters into the fixture template's
/// two slots. Deliberately trivial: what is under test is the substrate
/// around it, not the report.
let private revenueProducer =
    ReportProducer.create "test.revenue" "Revenue summary" [ quarterParameter ] (fun _scope parameters -> async {
        let quarter = parameters.TryFind "quarter" |> Option.defaultValue "?"

        return
            Ok {
                TemplateId = templateId
                Values = Map [ "title", TextValue $"Revenue — {quarter}"; "revenue", TextValue "1,234" ]
                FileNameStem = None
            }
    })

/// A producer whose edition is whatever `current` holds when it resolves.
let private editioned (key: string) (current: string ref) =
    ReportProducer.create key "Editioned" [] (fun _ _ -> async {
        ReportProducerRun.edition current.Value

        return
            Ok {
                TemplateId = templateId
                Values = Map [ "title", TextValue current.Value; "revenue", TextValue "1,234" ]
                FileNameStem = None
            }
    })

/// The revenue report without its parameter, under `test.linked`, naming
/// `path` as the page it is read at.
let private linkedRevenue (path: string) =
    {
        revenueProducer with
            Descriptor = {
                revenueProducer.Descriptor with
                    Key = "test.linked"
                    Parameters = []
            }
    }
    |> ReportProducer.withReadAt path

/// The template a published narrative fills, at its one placeholder.
let private briefTemplate: ReportTemplate = {
    Id = "brief"
    DisplayName = "Brief"
    Format = Markdown
    Body = Encoding.UTF8.GetBytes "# Brief\n\n{{body}}\n"
    Placeholders = [
        {
            Key = "body"
            DisplayName = "Body"
            Kind = Text
            Required = true
        }
    ]
    Version = 1
}

/// A narrative titled `title`, one plain section.
let private briefNarrative (title: string) : Narrative.NarrativeDocument = {
    Title = title
    Subtitle = None
    Provenance = None
    Lang = None
    CanonicalUrl = None
    Sections = [
        {
            Id = "summary"
            Heading = "Summary"
            Subheading = None
            Elements = [ Narrative.NarrativeElement.Paragraph [ Narrative.InlineSpan.Text title ] ]
        }
    ]
}

/// The tag the briefs below are published under.
let private briefTag = "grounded-run:brief"

/// Publish `title` as the newest brief at scope A, answering its stored id.
let private publishBrief (narratives: INarrativeStore) (title: string) : NarrativeId =
    narratives.PublishTagged(scopeA, "trade", None, briefNarrative title, [ briefTag ])
    |> Async.RunSynchronously

/// The producer delivering the brief a run last published, linked by
/// permalink at `insights/by-id/{id}`.
let private permalinkedBrief (narratives: INarrativeStore) =
    GroundedNarrativeProducer.fromLatest "test.brief" "Brief" narratives briefTag "brief" "body"
    |> ReportProducer.withPermalink "insights/by-id/{id}" "id"

/// The text of an inline email.
let private emailBody (email: EmailEnvelope) =
    match email.Content with
    | InlineEmail(_, body, _) -> body
    | other -> failtestf "expected an inline email, got %A" other

let private newSubscription: NewReportSubscription = {
    DisplayName = "Monday revenue"
    ProducerKey = "test.revenue"
    Parameters = Map [ "quarter", "Q3" ]
    Schedule = "0 6 * * 1"
    RecipientUserIds = [ "alice" ]
    Format = Markdown
    Enabled = true
    Digest = None
    TimeZone = None
    Audience = None
}

/// The subscription to `producerKey`, which takes no parameters.
let private subscriptionTo (producerKey: string) = {
    newSubscription with
        ProducerKey = producerKey
        Parameters = Map.empty
}

let private retryPolicy = {
    JobRetryPolicy.defaults with
        MaxAttempts = 3
}

/// `Delete` answers `Error` for every subscription blob while
/// `refusing` is set; every other operation passes through to `inner`.
type private SubscriptionDeleteRefusingBlobStorage(inner: BlobStorage.IBlobStorage, refusing: bool ref) =
    interface BlobStorage.IBlobStorage with
        member _.CanComposeFrom = false

        member _.ComposeFrom(_, _, _) =
            BlobStorage.composeNotSupported "test double"

        member _.Upload(c, n, content) = inner.Upload(c, n, content)
        member _.Download(c, n) = inner.Download(c, n)

        member _.Delete(c, n) =
            if refusing.Value && n.StartsWith ReportSubscription.StorePrefix then
                async { return Error "simulated storage delete refusal" }
            else
                inner.Delete(c, n)

        member _.List(c, prefix) = inner.List(c, prefix)
        member _.Exists(c, n) = inner.Exists(c, n)
        member _.GetMetadata(c, n) = inner.GetMetadata(c, n)

        member _.DownloadRange(c, n, offset, length) =
            inner.DownloadRange(c, n, offset, length)

        member _.Erase(c, prefix, policy, dryRun) = inner.Erase(c, prefix, policy, dryRun)

/// Records every blob written through it, so a test can read what was
/// persisted; every operation passes through to `inner`.
type private UploadRecordingBlobStorage(inner: BlobStorage.IBlobStorage, written: ResizeArray<string * byte[]>) =
    interface BlobStorage.IBlobStorage with
        member _.CanComposeFrom = false

        member _.ComposeFrom(_, _, _) =
            BlobStorage.composeNotSupported "test double"

        member _.Upload(c, n, content) =
            lock written (fun () -> written.Add($"{c}/{n}", content))
            inner.Upload(c, n, content)

        member _.Download(c, n) = inner.Download(c, n)
        member _.Delete(c, n) = inner.Delete(c, n)
        member _.List(c, prefix) = inner.List(c, prefix)
        member _.Exists(c, n) = inner.Exists(c, n)
        member _.GetMetadata(c, n) = inner.GetMetadata(c, n)

        member _.DownloadRange(c, n, offset, length) =
            inner.DownloadRange(c, n, offset, length)

        member _.Erase(c, prefix, policy, dryRun) = inner.Erase(c, prefix, policy, dryRun)

/// One wired-up world. Every test builds its own, so nothing leaks
/// between cases. `refuseSubscriptionDeletes` puts the store over a blob
/// layer that refuses subscription deletes while it is set;
/// `publicBaseUrl` is the deployment's public base URL; `disclosure` the
/// gate and principal a run checks figures with; `audiences` how an
/// audience is read; `deliveredThrough` wraps the sink the job sends with.
type private World
    (
        ?sink: RecordingSink,
        ?addresses: (string * string) list,
        ?refuseSubscriptionDeletes: bool ref,
        ?publicBaseUrl: string,
        ?disclosure: VectorKnowledgeTypes.IFactDisclosureGate * string,
        ?audiences: SubscriptionAudiences,
        ?addressBook: INotificationAddressBook,
        ?deliveredThrough: INotificationSink -> INotificationSink,
        ?written: ResizeArray<string * byte[]>
    ) =
    let blobs =
        let standard = ToolUp.Platform.Testing.Fakes.standardBlobStorage ()

        let refusing =
            match refuseSubscriptionDeletes with
            | Some refusing -> SubscriptionDeleteRefusingBlobStorage(standard, refusing) :> BlobStorage.IBlobStorage
            | None -> standard

        match written with
        | Some written -> UploadRecordingBlobStorage(refusing, written) :> BlobStorage.IBlobStorage
        | None -> refusing

    let subscriptions = ReportSubscriptionStore.create blobs

    let artefacts =
        ToolUp.Platform.Infra.DataObjectStore.DataObjectStore(blobs) :> IDataObjectStore

    let producers = ReportProducerRegistry()
    let templates = InMemoryTemplateStore()
    let renderers = ReportingCompose.buildDefaultRegistry ()
    let scheduler = RecordingScheduler()
    let audit = AuditCollector()
    let sink = defaultArg sink (RecordingSink())

    let addressBook =
        addressBook
        |> Option.defaultWith (fun () ->
            StubAddressBook(defaultArg addresses [ "alice", scopeA; "alice", scopeB; "bob", scopeA ])
            :> INotificationAddressBook)

    let deliverySink =
        match deliveredThrough with
        | Some wrap -> wrap (sink :> INotificationSink)
        | None -> sink :> INotificationSink

    do
        producers.Register revenueProducer |> ignore
        templates.Seed(scopeA, template)
        templates.Seed(scopeB, template)

    member _.Subscriptions = subscriptions
    member _.Producers = producers
    member _.Templates = templates
    member _.Scheduler = scheduler
    member _.Audit = audit
    member _.Sink = sink
    member _.Artefacts = artefacts
    member _.Blobs = blobs

    member _.JobDeps: ReportSubscriptionJobDeps = {
        Subscriptions = subscriptions
        Producers = producers
        Templates = templates
        Renderers = renderers
        Artefacts = artefacts
        AddressBook = addressBook
        Sink = deliverySink
        Audit = audit.Callback
        Config = ReportApiConfig.defaults
        RetryPolicy = retryPolicy
        Disclosure =
            disclosure
            |> Option.map (fun (gate, principal) ->
                ToolUp.Platform.Compose.CitationDisclosure.ofFactGate gate, principal)
        PublicBaseUrl = publicBaseUrl
        Audiences = audiences
        NoteWording = defaultWording
    }

    member _.ApiDeps: ReportSubscriptionApiHandler.ReportSubscriptionApiDeps = {
        Subscriptions = subscriptions
        Producers = producers
        Scheduler = scheduler
        RetryPolicy = retryPolicy
        Precision = JobPrecision.Minute
        Audiences = audiences
    }

    member this.Handler = ReportSubscriptionJobHandler.create this.JobDeps

    /// The API handler, with the job handler already registered against
    /// the scheduler — which is what a composition root does, and what
    /// `Schedule` refuses without.
    member this.Api(scopeId: string) =
        (scheduler :> IJobScheduler).RegisterHandler(ReportSubscription.JobHandlerName, this.Handler)

        ReportSubscriptionApiHandler.create this.ApiDeps "operator" scopeId

let private run = Async.RunSynchronously

let private expectOk result =
    match result with
    | Ok value -> value
    | Error e -> failtestf "expected Ok, got Error %A" e

let private expectError result =
    match result with
    | Error e -> e
    | Ok value -> failtestf "expected Error, got Ok %A" value

// ─── The digest a scheduled email can carry ──────────────────────────

/// The narrative a digest is drawn from: a figure citing a fact, a table
/// and a chart component, and two sections a digest may leave out.
let private dailyNarrative: Narrative.NarrativeDocument = {
    Title = "Daily trading"
    Subtitle = None
    Provenance = None
    Lang = None
    CanonicalUrl = None
    Sections = [
        {
            Id = "summary"
            Heading = "Summary"
            Subheading = None
            Elements = [
                Narrative.NarrativeElement.Paragraph [
                    Narrative.InlineSpan.Text "Sales rose to "
                    Narrative.InlineSpan.Metric("Revenue", "1.2m", Some "fact-revenue")
                    Narrative.InlineSpan.Text " this week."
                ]
                Narrative.NarrativeElement.Table(
                    [
                        "Region", Narrative.TableAlignment.Left
                        "Value", Narrative.TableAlignment.Right
                    ],
                    [
                        [ [ Narrative.InlineSpan.Text "North" ]; [ Narrative.InlineSpan.Text "42" ] ]
                    ]
                )
                Narrative.NarrativeElement.Component("chart", Map.empty)
            ]
        }
        {
            Id = "risks"
            Heading = "Risks"
            Subheading = None
            Elements = [
                Narrative.NarrativeElement.BulletList [ [ Narrative.InlineSpan.Text "Stock is low in the north." ] ]
            ]
        }
        {
            Id = "appendix"
            Heading = "Appendix"
            Subheading = None
            Elements = [
                Narrative.NarrativeElement.Paragraph [ Narrative.InlineSpan.Text "Methodology notes." ]
            ]
        }
    ]
}

/// A producer delivering `narrative` at `edition`, declaring the daily
/// narrative's sections. `resolves` counts its resolves.
let private narrated
    (key: string)
    (narrative: Narrative.NarrativeDocument ref)
    (edition: string ref)
    (resolves: int ref)
    =
    ReportProducer.create key "Narrated" [] (fun _ _ -> async {
        resolves.Value <- resolves.Value + 1
        ReportProducerRun.edition edition.Value
        ReportProducerRun.narrative narrative.Value

        return
            Ok {
                TemplateId = templateId
                Values = Map [ "title", TextValue "Daily"; "revenue", TextValue "in the digest" ]
                FileNameStem = None
            }
    })
    |> ReportProducer.withSections [ "summary"; "risks"; "appendix" ]

/// A gate permitting every fact at every surface, recording each surface
/// it was asked about.
type private PermittingGate() =
    let mutable surfaces = []
    member _.Surfaces = List.rev surfaces

    interface VectorKnowledgeTypes.IFactDisclosureGate with
        member _.Check(_, _, surface, factIds) = async {
            surfaces <- surface :: surfaces

            return
                factIds
                |> List.map (fun id -> id, VectorKnowledgeTypes.FactDisclosable)
                |> Map.ofList
        }

let private digestOf (sections: string list) (cap: int) (further: ReportDigestNarrative list) =
    Some {
        Sections = sections
        MaxCharacters = cap
        Further = further
    }

/// The subscription to the narrated producer `key` with `digest`.
let private digested (key: string) (digest: ReportDigest option) = {
    subscriptionTo key with
        Digest = digest
}

/// The HTML body of an inline email.
let private emailHtml (email: EmailEnvelope) =
    match email.Content with
    | InlineEmail(_, _, Some html) -> html
    | other -> failtestf "expected an inline email with an HTML body, got %A" other

let private emailSubject (email: EmailEnvelope) =
    match email.Content with
    | InlineEmail(subject, _, _) -> subject
    | other -> failtestf "expected an inline email, got %A" other

/// Run subscription `created` once at scope A.
let private tickOnce (world: World) (created: ReportSubscription) =
    world.Handler.Execute(jobContext scopeA 1 (ReportSubscriptionJobHandler.encodePayload created.Id))
    |> run

/// A dispatch of `created` at scope A, under scope A resolved as a
/// subscription's principal resolves it: a published-narrative producer
/// refuses the anonymous scope.
let private resolvedTick (world: World) (created: ReportSubscription) =
    let scope =
        ToolUp.Platform.Scope.StorageScopeResolver.ScopeResolution.ofStorageScope {
            ScopeId = scopeA
            Container = scopeA
            Persist = true
        }

    world.Handler.Execute(
        {
            jobContext scopeA 1 (ReportSubscriptionJobHandler.encodePayload created.Id) with
                Scope = scope
        }
    )
    |> run
// ─── An audience, read from the directory at each send ───────────────

/// A directory whose groups can be edited between sends. Each group holds
/// users and other groups; a read expands them transitively, as the seam
/// promises, and counts itself. `failing` makes every read an `Error`.
type private EditableDirectory() =
    let groups = Collections.Concurrent.ConcurrentDictionary<string, string list>()
    let addresses = Collections.Concurrent.ConcurrentDictionary<string, string>()
    let mutable reads = 0

    member val Failing = false with get, set
    member _.Reads = reads

    /// Put `entries` (user ids, or `group:<id>` for a nested group) in `groupId`.
    member _.SetGroup(groupId: string, entries: string list) = groups[groupId] <- entries

    member _.SetAddress(userId: string, email: string) = addresses[userId] <- email

    interface IAudienceDirectory with
        member this.GroupMembers groupIds = async {
            reads <- reads + 1

            if this.Failing then
                return Error "the directory answered 503"
            else
                let rec expand (seen: Set<string>) (groupId: string) : string list =
                    if seen.Contains groupId then
                        []
                    else
                        match groups.TryGetValue groupId with
                        | true, entries ->
                            entries
                            |> List.collect (fun entry ->
                                if entry.StartsWith "group:" then
                                    expand (seen.Add groupId) (entry.Substring 6)
                                else
                                    [ entry ])
                        | _ -> []

                return
                    Ok(
                        groupIds
                        |> List.collect (expand Set.empty)
                        |> List.distinct
                        |> List.choose (fun userId ->
                            match addresses.TryGetValue userId with
                            | true, email -> Some { UserId = userId; Email = email }
                            | _ -> None)
                    )
        }

/// A sink that resolves each recipient through `book` as a vendor sink does
/// at send time, records the addresses it reached, and hands the envelope on.
type private AddressReadingSink(book: INotificationAddressBook, inner: INotificationSink) =
    let reached = ResizeArray<string list>()

    /// The addresses each send reached, in send order.
    member _.Reached = reached |> List.ofSeq

    interface INotificationSink with
        member _.Kind = inner.Kind
        member _.Provider = "address-reading"

        member _.Send(scopeId, envelope) = async {
            match envelope.Notification with
            | TransactionalEmail email ->
                let! addresses =
                    email.Recipients
                    |> List.map (fun recipient -> book.ResolveEmail(recipient, scopeId))
                    |> Async.Sequential

                reached.Add(
                    addresses
                    |> Array.choose id
                    |> Array.map _.Address
                    |> Array.sort
                    |> List.ofArray
                )
            | _ -> ()

            return! inner.Send(scopeId, envelope)
        }

/// The board's readers: directory group `g-board` maps to role `board`.
let private boardAudiences (directory: EditableDirectory) : SubscriptionAudiences =
    SubscriptionAudiences.ofGroupAliases (Map [ "g-board", "board" ]) directory

/// A world whose subscriptions may name the `board` audience, delivering
/// through the shipped address book.
let private audienceWorld (directory: EditableDirectory) (written: ResizeArray<string * byte[]> option) =
    let book =
        ToolUp.Platform.Jobs.NotificationAddressBook.NoOpNotificationAddressBook()

    let reading = ref None

    let world =
        World(
            audiences = boardAudiences directory,
            addressBook = book,
            deliveredThrough =
                (fun inner ->
                    let sink = AddressReadingSink(book, inner)
                    reading.Value <- Some sink
                    sink :> INotificationSink),
            ?written = written
        )

    world, (fun () -> Option.get reading.Value)

/// The revenue subscription, addressed to the `board` audience.
let private toBoard (operational: string list) = {
    newSubscription with
        RecipientUserIds = []
        Audience =
            Some {
                Role = "board"
                OperationalRecipientUserIds = operational
            }
}

[<Tests>]
let tests =
    testList "Phase 534 — scheduled report subscriptions" [

        testList "534.A — producer registry" [

            test "a producer is discoverable by key and by descriptor" {
                let registry = ReportProducerRegistry()
                registry.Register revenueProducer |> expectOk

                Expect.isSome (registry.TryResolve "test.revenue") "the registered key resolves"
                Expect.isNone (registry.TryResolve "test.absent") "an unregistered key resolves to None"

                Expect.equal
                    (registry.Descriptors |> List.map _.Key)
                    [ "test.revenue" ]
                    "the descriptor set is what an admin surface lists"
            }

            test "a contested key is refused, naming both claimants" {
                let registry = ReportProducerRegistry()
                registry.Register revenueProducer |> expectOk

                let rival =
                    ReportProducer.create "test.revenue" "Someone else's revenue" [] (fun _ _ -> async {
                        return Error "never called"
                    })

                let error = registry.Register rival |> expectError

                Expect.stringContains error "already registered" "the refusal says why"
                Expect.stringContains error "Revenue summary" "it names the incumbent"
                Expect.stringContains error "Someone else's revenue" "and the challenger"

                Expect.equal
                    (registry.TryResolve "test.revenue" |> Option.map _.Descriptor.DisplayName)
                    (Some "Revenue summary")
                    "the incumbent is not displaced by the refused registration"
            }

            test "parameter validation refuses a missing required value and an out-of-set choice" {
                let schema = [ quarterParameter ]

                Expect.equal
                    (ReportSubscription.validateParameters schema Map.empty)
                    (Error(InvalidParameter("quarter", "required, but no value was supplied")))
                    "an absent required parameter is refused"

                // Whitespace is the same condition as absence — a form
                // posts "" for a field the user left alone.
                Expect.isError
                    (ReportSubscription.validateParameters schema (Map [ "quarter", "  " ]))
                    "a blank required parameter is refused"

                let outOfSet =
                    ReportSubscription.validateParameters schema (Map [ "quarter", "Q9" ])
                    |> expectError

                match outOfSet with
                | InvalidParameter("quarter", reason) ->
                    Expect.stringContains reason "Q9" "the refusal quotes the offending value"
                    Expect.stringContains reason "Q1" "and enumerates the permitted set"
                | other -> failtestf "expected InvalidParameter, got %A" other

                Expect.equal
                    (ReportSubscription.validateParameters schema (Map [ "quarter", "Q3" ]))
                    (Ok())
                    "a valid value passes"
            }

            test "an unrestricted producer accepts any format; a restricted one does not" {
                Expect.equal (ReportSubscription.validateFormat [] Docx) (Ok()) "no declaration means no restriction"

                Expect.equal
                    (ReportSubscription.validateFormat [ Markdown; Html ] Markdown)
                    (Ok())
                    "a declared format is accepted"

                Expect.equal
                    (ReportSubscription.validateFormat [ Markdown; Html ] Docx)
                    (Error(UnsupportedFormat(Docx, [ Markdown; Html ])))
                    "an undeclared format is refused, naming what IS served"
            }
        ]

        testList "534.A — the subscription store" [

            test "a subscription round-trips through the blob store with its cron intact" {
                let world = World()
                let api = world.Api scopeA

                let created = api.CreateSubscription newSubscription |> run |> expectOk

                Expect.equal created.Schedule "0 6 * * 1" "the cron expression survives the write"
                Expect.equal created.ScopeId scopeA "the scope is stamped server-side"
                Expect.equal created.CreatedBy "operator" "so is the principal"
                Expect.equal created.LastRun NeverRun "a fresh subscription has never run"

                let read = world.Subscriptions.Get(scopeA, created.Id) |> run |> Option.get

                Expect.equal read created "the record read back is the record written"

                Expect.equal
                    (api.ListSubscriptions() |> run |> List.map _.Id)
                    [ created.Id ]
                    "and it lists at its scope"
            }

            test "an unparseable cron is refused at create, not discovered at the first tick" {
                let world = World()
                let api = world.Api scopeA

                let error =
                    api.CreateSubscription {
                        newSubscription with
                            Schedule = "every monday please"
                    }
                    |> run
                    |> expectError

                match error with
                | InvalidSchedule(expr, reason) ->
                    Expect.equal expr "every monday please" "the refusal round-trips the expression"
                    Expect.isNotEmpty reason "and carries the parser's reason"
                | other -> failtestf "expected InvalidSchedule, got %A" other

                Expect.isEmpty (world.Subscriptions.List scopeA |> run) "nothing was persisted"
                Expect.isEmpty world.Scheduler.Jobs "and nothing was scheduled"
            }

            test "a subscription with no recipients is refused" {
                let world = World()

                let error =
                    (world.Api scopeA).CreateSubscription {
                        newSubscription with
                            RecipientUserIds = []
                    }
                    |> run
                    |> expectError

                Expect.equal error NoRecipients "a report delivered to nobody is a mistake, not a posture"
            }

            test "a subscription naming an unregistered producer is refused" {
                let world = World()

                let error =
                    (world.Api scopeA).CreateSubscription {
                        newSubscription with
                            ProducerKey = "test.absent"
                    }
                    |> run
                    |> expectError

                Expect.equal error (UnknownProducer "test.absent") "the key is named back"
            }

            test "creating a subscription registers a cron job carrying its id" {
                let world = World()

                let created =
                    (world.Api scopeA).CreateSubscription newSubscription |> run |> expectOk

                let job =
                    world.Scheduler.JobFor created.Id
                    |> Option.defaultWith (fun () -> failtest "no job was registered for the subscription")

                Expect.equal job.Handler ReportSubscription.JobHandlerName "under the platform handler name"
                Expect.equal job.Trigger (CronTrigger "0 6 * * 1") "with the subscription's schedule"
                Expect.equal job.ScopeId scopeA "at the subscription's scope"
                Expect.equal job.RetryPolicy retryPolicy "carrying the composed retry policy"

                Expect.equal
                    (ReportSubscriptionJobHandler.decodePayload job.Payload
                     |> Option.map _.SubscriptionId)
                    (Some created.Id)
                    "and a payload the handler can decode back to the subscription id"
            }

            test "a subscription naming a time zone registers a cron job read in that zone" {
                let world = World()

                let created =
                    (world.Api scopeA).CreateSubscription {
                        newSubscription with
                            TimeZone = Some "Europe/London"
                    }
                    |> run
                    |> expectOk

                Expect.equal created.TimeZone (Some "Europe/London") "the zone is stored"

                let read = world.Subscriptions.Get(scopeA, created.Id) |> run |> Option.get
                Expect.equal read created "and read back with the record"

                let job =
                    world.Scheduler.JobFor created.Id
                    |> Option.defaultWith (fun () -> failtest "no job was registered for the subscription")

                Expect.equal
                    job.Trigger
                    (ZonedCronTrigger("0 6 * * 1", "Europe/London"))
                    "the job reads the schedule on London's wall clock"

                // Mondays either side of both 2026 UK clock changes: 06:00 local
                // is 06:00 UTC in winter and 05:00 UTC in summer.
                let after (y: int) (mo: int) (d: int) =
                    SchedulerPolicy.computeNextRunAt job.Trigger (DateTime(y, mo, d, 12, 0, 0, DateTimeKind.Utc))

                let at (y: int) (mo: int) (d: int) (h: int) =
                    Some(DateTime(y, mo, d, h, 0, 0, DateTimeKind.Utc))

                Expect.equal (after 2026 3 17) (at 2026 3 23 6) "06:00 GMT on the Monday before the clocks go forward"
                Expect.equal (after 2026 3 24) (at 2026 3 30 5) "06:00 BST on the Monday after"
                Expect.equal (after 2026 10 13) (at 2026 10 19 5) "06:00 BST on the Monday before the clocks go back"
                Expect.equal (after 2026 10 20) (at 2026 10 26 6) "06:00 GMT on the Monday after"
            }

            test "a subscription naming no zone registers the job it always did" {
                let world = World()

                let created =
                    (world.Api scopeA).CreateSubscription newSubscription |> run |> expectOk

                let job = world.Scheduler.JobFor created.Id |> Option.get
                Expect.isNone created.TimeZone "no zone is stored"
                Expect.equal job.Trigger (CronTrigger "0 6 * * 1") "a UTC cron trigger"

                Expect.equal
                    (job.Idempotency |> Option.map _.Key)
                    (Some $"report-subscription-{created.Id}@0 6 * * 1")
                    "under the key it always had"
            }

            test "a blank zone is no zone" {
                let world = World()

                let created =
                    (world.Api scopeA).CreateSubscription {
                        newSubscription with
                            TimeZone = Some "  "
                    }
                    |> run
                    |> expectOk

                Expect.isNone created.TimeZone "a form's untouched field is UTC"
            }

            test "an unknown time zone is refused at create and at update, and nothing is scheduled for it" {
                let world = World()
                let api = world.Api scopeA

                let unknown = {
                    newSubscription with
                        TimeZone = Some "Mars/Olympus_Mons"
                }

                match api.CreateSubscription unknown |> run |> expectError with
                | UnknownTimeZone(zone, reason) ->
                    Expect.equal zone "Mars/Olympus_Mons" "the refusal names the zone"

                    Expect.stringContains
                        (SubscriptionError.toMessage (UnknownTimeZone(zone, reason)))
                        zone
                        "so does its message"
                | other -> failtestf "expected UnknownTimeZone, got %A" other

                Expect.isEmpty (world.Subscriptions.List scopeA |> run) "nothing was persisted"
                Expect.isEmpty world.Scheduler.Jobs "and nothing was scheduled"

                let created = api.CreateSubscription newSubscription |> run |> expectOk

                match api.UpdateSubscription(created.Id, unknown) |> run |> expectError with
                | UnknownTimeZone("Mars/Olympus_Mons", _) -> ()
                | other -> failtestf "expected UnknownTimeZone at update, got %A" other

                Expect.equal
                    (world.Scheduler.JobFor created.Id |> Option.map _.Trigger)
                    (Some(CronTrigger "0 6 * * 1"))
                    "the job keeps the schedule it had"
            }

            test "changing only the zone moves the job, as a changed cadence does" {
                let world = World()
                let api = world.Api scopeA
                let created = api.CreateSubscription newSubscription |> run |> expectOk

                let zoned =
                    api.UpdateSubscription(
                        created.Id,
                        {
                            newSubscription with
                                TimeZone = Some "Europe/London"
                        }
                    )
                    |> run
                    |> expectOk

                Expect.equal zoned.TimeZone (Some "Europe/London") "the zone is stored"
                Expect.equal (List.length world.Scheduler.Jobs) 1 "the old job was cancelled, not left beside it"

                Expect.equal
                    (world.Scheduler.JobFor created.Id |> Option.map _.Trigger)
                    (Some(ZonedCronTrigger("0 6 * * 1", "Europe/London")))
                    "and the one job reads the schedule in the zone"

                api.UpdateSubscription(created.Id, newSubscription) |> run |> expectOk |> ignore

                Expect.equal
                    (world.Scheduler.JobFor created.Id |> Option.map _.Trigger)
                    (Some(CronTrigger "0 6 * * 1"))
                    "and clearing the zone moves it back to UTC"
            }

            test "a subscription stored before zones existed reads back with no zone" {
                let world = World()
                let api = world.Api scopeA
                let created = api.CreateSubscription newSubscription |> run |> expectOk
                let blob = $"{ReportSubscription.StorePrefix}/{scopeA}/{created.Id}.json"

                // Rewrite the stored record as a version without the member wrote it.
                let stored =
                    world.Blobs.Download(ScopeKey.PlatformContainer, blob)
                    |> run
                    |> Result.defaultWith failwith
                    |> Encoding.UTF8.GetString

                let before =
                    let document = System.Text.Json.Nodes.JsonNode.Parse(stored).AsObject()
                    Expect.isTrue (document.Remove "TimeZone") "the record carries the member today"
                    document.ToJsonString()

                world.Blobs.Upload(ScopeKey.PlatformContainer, blob, Encoding.UTF8.GetBytes before)
                |> run
                |> Result.defaultWith failwith
                |> ignore

                let read = world.Subscriptions.Get(scopeA, created.Id) |> run |> Option.get
                Expect.isNone read.TimeZone "an absent zone is UTC"
                Expect.equal read created "and the record is otherwise the one written"
            }

            test "re-saving a subscription updates its job rather than accumulating one per save" {
                let world = World()
                let api = world.Api scopeA
                let created = api.CreateSubscription newSubscription |> run |> expectOk

                let updated =
                    api.UpdateSubscription(
                        created.Id,
                        {
                            newSubscription with
                                Schedule = "30 7 * * 2"
                        }
                    )
                    |> run
                    |> expectOk

                Expect.equal updated.Schedule "30 7 * * 2" "the new schedule is stored"
                Expect.equal updated.CreatedAt created.CreatedAt "provenance is preserved across an update"
                Expect.equal (List.length world.Scheduler.Jobs) 1 "the idempotency key kept it to one job"

                Expect.equal
                    (world.Scheduler.JobFor created.Id |> Option.map _.Trigger)
                    (Some(CronTrigger "30 7 * * 2"))
                    "and that one job took the new cron"
            }

            test "pausing disables the job and keeps the record; resuming re-enables it" {
                let world = World()
                let api = world.Api scopeA
                let created = api.CreateSubscription newSubscription |> run |> expectOk

                let paused = api.SetSubscriptionEnabled(created.Id, false) |> run |> expectOk
                Expect.isFalse paused.Enabled "the record records the pause"

                Expect.equal
                    (world.Scheduler.JobFor created.Id |> Option.map _.Status)
                    (Some JobStatus.Disabled)
                    "and the job is disabled rather than cancelled"

                let resumed = api.SetSubscriptionEnabled(created.Id, true) |> run |> expectOk
                Expect.isTrue resumed.Enabled "resuming flips it back"

                Expect.equal
                    (world.Scheduler.JobFor created.Id |> Option.map _.Status)
                    (Some JobStatus.Active)
                    "and re-enables the job"
            }

            test "deleting cancels the job and removes the record" {
                let world = World()
                let api = world.Api scopeA
                let created = api.CreateSubscription newSubscription |> run |> expectOk

                api.DeleteSubscription created.Id |> run |> expectOk

                Expect.isNone (world.Subscriptions.Get(scopeA, created.Id) |> run) "the record is gone"
                Expect.isNone (world.Scheduler.JobFor created.Id) "and so is its job"
            }

            test "run-now fires the job through the scheduler rather than inline" {
                let world = World()
                let api = world.Api scopeA
                let created = api.CreateSubscription newSubscription |> run |> expectOk

                api.RunSubscriptionNow created.Id |> run |> expectOk

                Expect.equal (List.length world.Scheduler.Triggered) 1 "exactly one manual fire"

                Expect.equal
                    (world.Scheduler.Triggered |> List.map snd)
                    [ "operator" ]
                    "attributed to the calling principal, so the run history says who asked"
            }
        ]

        testList "534.B — execution" [

            test "a scheduled run renders, versions the artefact, and delivers to the recipients" {
                let world = World()

                let created =
                    (world.Api scopeA).CreateSubscription newSubscription |> run |> expectOk

                let result =
                    world.Handler.Execute(jobContext scopeA 1 (ReportSubscriptionJobHandler.encodePayload created.Id))
                    |> run

                Expect.equal result Success "the run succeeded"

                // Delivered.
                Expect.equal (List.length world.Sink.Emails) 1 "one email was sent"
                let scope, email = world.Sink.Emails |> List.head
                Expect.equal scope scopeA "at the subscription's scope"
                Expect.equal email.Recipients [ RecipientId.User(UserId "alice") ] "to the resolvable recipient"

                Expect.isSome email.CorrelationId "carrying a correlation id so a retry de-duplicates at the vendor"

                // Versioned, and browsable through the ordinary
                // data-object surface.
                let objectId = ReportSubscription.artefactObjectId created.Id
                let stored = world.Artefacts.Get(scopeA, objectId) |> run

                match stored with
                | Ok(artefact, bytes) ->
                    Expect.equal artefact.Version 1 "the first run is version 1"

                    Expect.stringContains
                        (Encoding.UTF8.GetString bytes)
                        "Revenue — Q3"
                        "and the artefact is the rendered report, with the producer's parameters applied"
                | Error e -> failtestf "expected the artefact to be readable, got %A" e

                // Recorded on the subscription.
                let after = world.Subscriptions.Get(scopeA, created.Id) |> run |> Option.get

                match after.LastRun with
                | RunSucceeded(_, key, version, deliveredTo) ->
                    Expect.equal key objectId "the outcome points at the artefact"
                    Expect.equal version 1 "at the version it wrote"
                    Expect.equal deliveredTo 1 "and records who it reached"
                | other -> failtestf "expected RunSucceeded, got %A" other

                // Audited.
                match world.Audit.Last with
                | Some entry ->
                    Expect.equal entry.SubscriptionId created.Id "the audit names the subscription"
                    Expect.equal entry.Failure None "and records no failure"
                    Expect.equal entry.DeliveredTo 1 "with the delivery count"
                | None -> failtest "the run emitted no audit event"
            }

            test "a second run appends a version — the run history IS the version chain" {
                let world = World()

                let created =
                    (world.Api scopeA).CreateSubscription newSubscription |> run |> expectOk

                let payload = ReportSubscriptionJobHandler.encodePayload created.Id

                world.Handler.Execute(jobContext scopeA 1 payload) |> run |> ignore
                world.Handler.Execute(jobContext scopeA 1 payload) |> run |> ignore

                let versions =
                    world.Artefacts.ListVersions(scopeA, ReportSubscription.artefactObjectId created.Id)
                    |> run

                Expect.equal (List.length versions) 2 "two runs, two versions"
            }

            test "a recipient with no resolvable address is skipped, not a failure" {
                // bob has no address at scopeA in this world.
                let world = World(addresses = [ "alice", scopeA ])

                let created =
                    (world.Api scopeA).CreateSubscription {
                        newSubscription with
                            RecipientUserIds = [ "alice"; "bob" ]
                    }
                    |> run
                    |> expectOk

                let result =
                    world.Handler.Execute(jobContext scopeA 1 (ReportSubscriptionJobHandler.encodePayload created.Id))
                    |> run

                Expect.equal result Success "the run still succeeds"

                let _, email = world.Sink.Emails |> List.head

                Expect.equal
                    email.Recipients
                    [ RecipientId.User(UserId "alice") ]
                    "only the reachable recipient is addressed"

                match world.Audit.Last with
                | Some entry ->
                    Expect.equal entry.DeliveredTo 1 "one delivered"
                    Expect.equal entry.SkippedRecipients 1 "one skipped, and visible to an operator"
                | None -> failtest "no audit event"
            }

            test "a subscription nobody can be reached at fails terminally, naming the condition" {
                let world = World(addresses = [])

                let created =
                    (world.Api scopeA).CreateSubscription newSubscription |> run |> expectOk

                let result =
                    world.Handler.Execute(jobContext scopeA 1 (ReportSubscriptionJobHandler.encodePayload created.Id))
                    |> run

                match result with
                | PermanentFailure reason ->
                    Expect.stringContains reason "no recipient" "the reason names what is wrong"
                | other -> failtestf "expected PermanentFailure, got %A" other
            }

            test "a producer that cannot resolve fails permanently — waiting will not help" {
                let world = World()

                world.Producers.Register(
                    ReportProducer.create "test.broken" "Broken" [] (fun _ _ -> async {
                        return Error "the upstream dataset was retired"
                    })
                )
                |> expectOk

                let created =
                    (world.Api scopeA).CreateSubscription {
                        newSubscription with
                            ProducerKey = "test.broken"
                            Parameters = Map.empty
                    }
                    |> run
                    |> expectOk

                let result =
                    world.Handler.Execute(jobContext scopeA 1 (ReportSubscriptionJobHandler.encodePayload created.Id))
                    |> run

                match result with
                | PermanentFailure reason ->
                    Expect.stringContains reason "the upstream dataset was retired" "the producer's reason survives"
                | other -> failtestf "expected PermanentFailure, got %A" other

                // No REPORT was delivered — but the terminal failure did
                // announce itself, which is the whole point of the
                // warning path and not an absence of delivery.
                Expect.equal
                    world.Sink.Subjects
                    [ "Monday revenue — scheduled report failed" ]
                    "the only thing sent was the failure warning"
            }

            test "a deleted or paused subscription is a clean no-op, never a dead-letter" {
                let world = World()
                let api = world.Api scopeA
                let created = api.CreateSubscription newSubscription |> run |> expectOk
                let payload = ReportSubscriptionJobHandler.encodePayload created.Id

                api.SetSubscriptionEnabled(created.Id, false) |> run |> expectOk |> ignore

                Expect.equal
                    (world.Handler.Execute(jobContext scopeA 1 payload) |> run)
                    Success
                    "a paused subscription does nothing and reports success"

                api.DeleteSubscription created.Id |> run |> expectOk

                Expect.equal
                    (world.Handler.Execute(jobContext scopeA 1 payload) |> run)
                    Success
                    "so does one deleted between the tick and the dispatch"

                Expect.isEmpty world.Sink.Emails "and neither delivered anything"
            }

            test "a malformed payload fails permanently" {
                let world = World()

                match world.Handler.Execute(jobContext scopeA 1 "{\"nonsense\":true}") |> run with
                | PermanentFailure _ -> ()
                | other -> failtestf "expected PermanentFailure, got %A" other
            }
        ]

        testList "534.B — retry" [

            test "a transient sink failure retries, then goes terminal on the last attempt" {
                let sink = RecordingSink()
                sink.Program(SinkResult.TransientFailure "vendor 503")
                sink.Program(SinkResult.TransientFailure "vendor 503")
                sink.Program(SinkResult.TransientFailure "vendor 503")

                let world = World(sink = sink)

                let created =
                    (world.Api scopeA).CreateSubscription newSubscription |> run |> expectOk

                let payload = ReportSubscriptionJobHandler.encodePayload created.Id

                // Attempts 1 and 2 of 3: the scheduler should try again.
                for attempt in 1..2 do
                    match world.Handler.Execute(jobContext scopeA attempt payload) |> run with
                    | TransientFailure reason ->
                        Expect.stringContains reason "vendor 503" "the vendor's reason rides the failure"
                    | other -> failtestf "attempt %d: expected TransientFailure, got %A" attempt other

                let midway = world.Subscriptions.Get(scopeA, created.Id) |> run |> Option.get

                match midway.LastRun with
                | RunFailed(_, _, terminal) -> Expect.isFalse terminal "a retryable attempt is not recorded as terminal"
                | other -> failtestf "expected RunFailed, got %A" other

                // Attempt 3 of 3 exhausts the composed policy.
                match world.Handler.Execute(jobContext scopeA 3 payload) |> run with
                | PermanentFailure _ -> ()
                | other -> failtestf "attempt 3: expected PermanentFailure, got %A" other

                let after = world.Subscriptions.Get(scopeA, created.Id) |> run |> Option.get

                match after.LastRun with
                | RunFailed(_, _, terminal) -> Expect.isTrue terminal "the last attempt is recorded as terminal"
                | other -> failtestf "expected RunFailed, got %A" other

                match world.Audit.Last with
                | Some entry ->
                    Expect.isTrue entry.Terminal "and audited as terminal"
                    Expect.equal entry.Attempt 3 "at the attempt that exhausted the budget"
                | None -> failtest "no audit event"

                // The terminal attempt announces itself — the people who
                // would have received the report are told it did not
                // arrive.
                Expect.contains
                    world.Sink.Subjects
                    "Monday revenue — scheduled report failed"
                    "the terminal failure sent a warning notification"

                Expect.equal
                    (world.Sink.Subjects |> List.filter (fun s -> s.EndsWith "failed") |> List.length)
                    1
                    "exactly one warning — the retryable attempts stayed quiet"
            }

            test "a permanent sink failure is terminal on the first attempt" {
                let sink = RecordingSink()
                sink.Program(SinkResult.PermanentFailure "recipient rejected")

                let world = World(sink = sink)

                let created =
                    (world.Api scopeA).CreateSubscription newSubscription |> run |> expectOk

                match
                    world.Handler.Execute(jobContext scopeA 1 (ReportSubscriptionJobHandler.encodePayload created.Id))
                    |> run
                with
                | PermanentFailure reason ->
                    Expect.stringContains reason "recipient rejected" "the sink's reason survives"
                | other -> failtestf "expected PermanentFailure, got %A" other

                Expect.contains
                    world.Sink.Subjects
                    "Monday revenue — scheduled report failed"
                    "and it announces immediately rather than after a retry budget it will not use"
            }

            test "a sink-level skip is a success, not a retry" {
                let sink = RecordingSink()
                sink.Program(SinkResult.Skipped "team preferences disabled email")

                let world = World(sink = sink)

                let created =
                    (world.Api scopeA).CreateSubscription newSubscription |> run |> expectOk

                match
                    world.Handler.Execute(jobContext scopeA 1 (ReportSubscriptionJobHandler.encodePayload created.Id))
                    |> run
                with
                | SuccessWithWarning warning ->
                    Expect.stringContains
                        warning
                        "reached nobody"
                        "the sink decided correctly not to deliver, and the run row says nobody received it"

                    Expect.stringContains warning "all 1 recipient(s)" "naming the count"
                | other -> failtestf "expected a success with a warning, not a retry: got %A" other

                match world.Audit.Last with
                | Some entry -> Expect.equal entry.DeliveredTo 0 "and the audit is honest that nobody received it"
                | None -> failtest "no audit event"
            }
        ]

        testList "a run with nothing new skips; a delivery names where to read it" [

            test "a producer reporting the edition it last delivered is skipped, and a new edition is delivered once" {
                let world = World()
                let current = ref "edition-1"

                world.Producers.Register(editioned "test.editioned" current) |> expectOk

                let created =
                    (world.Api scopeA).CreateSubscription(subscriptionTo "test.editioned")
                    |> run
                    |> expectOk

                let tick () =
                    world.Handler.Execute(jobContext scopeA 1 (ReportSubscriptionJobHandler.encodePayload created.Id))
                    |> run

                let versions () =
                    world.Artefacts.ListVersions(scopeA, ReportSubscription.artefactObjectId created.Id)
                    |> run

                Expect.equal (tick ()) Success "the first edition is delivered"
                Expect.equal (List.length world.Sink.Emails) 1 "one email"

                Expect.equal
                    (versions ()
                     |> List.map (fun v -> v.Metadata.TryFind ReportSubscriptionJobHandler.EditionMetadataKey))
                    [ Some "edition-1" ]
                    "the artefact records the edition it delivered"

                for attempt in 1..2 do
                    match tick () with
                    | SuccessWithWarning reason ->
                        Expect.stringContains reason "skipped" "the run row reads succeeded, with the reason"
                        Expect.stringContains reason "edition-1" "naming the edition already delivered"
                    | other -> failtestf "tick %d: expected a skip, got %A" (attempt + 1) other

                    match (world.Subscriptions.Get(scopeA, created.Id) |> run |> Option.get).LastRun with
                    | RunSkipped(_, reason, lastDelivered) ->
                        Expect.stringContains reason "nothing new" "the subscription records the skip and its reason"

                        Expect.equal
                            lastDelivered
                            (Some "edition-1")
                            "and carries the edition it last delivered forward"
                    | other -> failtestf "expected RunSkipped, got %A" other

                Expect.equal (List.length world.Sink.Emails) 1 "a skip sends nothing, not even a failure warning"
                Expect.equal (List.length (versions ())) 1 "and persists nothing"
                Expect.equal (List.length world.Audit.Entries) 1 "and is not audited, having egressed nothing"

                current.Value <- "edition-2"

                Expect.equal (tick ()) Success "a new edition is delivered"
                Expect.equal (List.length world.Sink.Emails) 2 "once"
                Expect.equal (List.length (versions ())) 2 "as a new version"
            }

            test "a producer that has nothing to deliver skips; nothing is rendered, persisted, sent or retried" {
                let world = World()

                world.Producers.Register(
                    ReportProducer.create "test.nothing-yet" "Nothing yet" [] (fun _ _ -> async {
                        return ReportProducerRun.skip "nothing has been published yet"
                    })
                )
                |> expectOk

                let created =
                    (world.Api scopeA).CreateSubscription(subscriptionTo "test.nothing-yet")
                    |> run
                    |> expectOk

                Expect.equal
                    (world.Handler.Execute(jobContext scopeA 1 (ReportSubscriptionJobHandler.encodePayload created.Id))
                     |> run)
                    (SuccessWithWarning "skipped: nothing has been published yet")
                    "a skip is a success, never a failure the scheduler retries"

                Expect.isEmpty world.Sink.Emails "nothing was sent: no report, no failure warning"

                Expect.isEmpty
                    (world.Artefacts.ListVersions(scopeA, ReportSubscription.artefactObjectId created.Id)
                     |> run)
                    "nothing was persisted"

                match (world.Subscriptions.Get(scopeA, created.Id) |> run |> Option.get).LastRun with
                | RunSkipped(_, reason, lastDelivered) ->
                    Expect.equal reason "nothing has been published yet" "the reason is recorded"
                    Expect.isNone lastDelivered "and nothing has been delivered yet"
                | other -> failtestf "expected RunSkipped, got %A" other
            }

            test "the email links to the page the producer names under the deployment's public base URL" {
                let world = World(publicBaseUrl = "https://reports.example.test/")

                world.Producers.Register(linkedRevenue "/insights/latest") |> expectOk

                let created =
                    (world.Api scopeA).CreateSubscription(subscriptionTo "test.linked")
                    |> run
                    |> expectOk

                Expect.equal
                    (world.Handler.Execute(jobContext scopeA 1 (ReportSubscriptionJobHandler.encodePayload created.Id))
                     |> run)
                    Success
                    "delivered"

                let body = world.Sink.Emails |> List.exactlyOne |> snd |> emailBody

                Expect.stringContains
                    body
                    "Read it at https://reports.example.test/insights/latest"
                    "the base URL and the path, joined once"

                Expect.isFalse (body.Contains "report history") "and the mail points at the page instead"
            }

            test "with no base URL, or no path, the email is unchanged" {
                let unlinkedBody (world: World) (subscription: NewReportSubscription) =
                    let created = (world.Api scopeA).CreateSubscription subscription |> run |> expectOk

                    world.Handler.Execute(jobContext scopeA 1 (ReportSubscriptionJobHandler.encodePayload created.Id))
                    |> run
                    |> ignore

                    world.Sink.Emails |> List.exactlyOne |> snd |> emailBody

                let noBase = World()
                noBase.Producers.Register(linkedRevenue "/insights/latest") |> expectOk
                let noPath = World(publicBaseUrl = "https://reports.example.test")

                for body in
                    [
                        unlinkedBody noBase (subscriptionTo "test.linked")
                        unlinkedBody noPath newSubscription
                    ] do
                    Expect.stringContains
                        body
                        "Retrieve it through your deployment's report history."
                        "the mail points at the report history, as it always has"

                    Expect.isFalse (body.Contains "Read it at") "and carries no link"
            }

            test "a whole URL named as the read-at path is not linked, and the run row says why" {
                let world = World(publicBaseUrl = "https://reports.example.test")

                world.Producers.Register(linkedRevenue "https://elsewhere.example.test/report")
                |> expectOk

                let created =
                    (world.Api scopeA).CreateSubscription(subscriptionTo "test.linked")
                    |> run
                    |> expectOk

                match
                    world.Handler.Execute(jobContext scopeA 1 (ReportSubscriptionJobHandler.encodePayload created.Id))
                    |> run
                with
                | SuccessWithWarning warning -> Expect.stringContains warning "not a path" "the warning names the fault"
                | other -> failtestf "expected a success with a warning, got %A" other

                let body = world.Sink.Emails |> List.exactlyOne |> snd |> emailBody
                Expect.isFalse (body.Contains "elsewhere") "and the mail does not carry the URL"
            }

            test "a permalink links each delivery to the narrative it announces, by its stored id" {
                let world = World(publicBaseUrl = "https://reports.example.test")
                world.Templates.Seed(scopeA, briefTemplate)
                let narratives = InMemoryNarrativeStore() :> INarrativeStore
                world.Producers.Register(permalinkedBrief narratives) |> expectOk

                let created =
                    (world.Api scopeA).CreateSubscription(subscriptionTo "test.brief")
                    |> run
                    |> expectOk

                let monday = publishBrief narratives "Monday"
                Expect.equal (resolvedTick world created) Success "Monday's brief delivered"
                let tuesday = publishBrief narratives "Tuesday"
                Expect.equal (resolvedTick world created) Success "Tuesday's brief delivered"

                let bodies = world.Sink.Emails |> List.map (snd >> emailBody)
                Expect.equal bodies.Length 2 "one email per publication"

                Expect.stringContains
                    bodies[0]
                    $"Read it at https://reports.example.test/insights/by-id/{monday:D}"
                    "the first email links to Monday's brief by the id it is stored under"

                Expect.stringContains
                    bodies[1]
                    $"Read it at https://reports.example.test/insights/by-id/{tuesday:D}"
                    "the second to Tuesday's"

                // What the permalink page reads: the narrative stored under
                // the id the link carries, whatever was published after it.
                let opened = narratives.Get(scopeA, monday) |> run |> Option.map _.Document.Title
                Expect.equal opened (Some "Monday") "Monday's link still opens Monday's brief after Tuesday's"
                Expect.isFalse (bodies[0].Contains(string tuesday)) "and never names the newer one"
            }

            test "with no public base URL a permalink delivery carries no link, and the run row names the setting" {
                let world = World()
                world.Templates.Seed(scopeA, briefTemplate)
                let narratives = InMemoryNarrativeStore() :> INarrativeStore
                world.Producers.Register(permalinkedBrief narratives) |> expectOk

                let created =
                    (world.Api scopeA).CreateSubscription(subscriptionTo "test.brief")
                    |> run
                    |> expectOk

                publishBrief narratives "Monday" |> ignore

                match resolvedTick world created with
                | SuccessWithWarning warning ->
                    Expect.stringContains warning "PublicBaseUrl" "the warning names the missing setting"
                | other -> failtestf "expected a success with a warning, got %A" other

                let body = world.Sink.Emails |> List.exactlyOne |> snd |> emailBody
                Expect.isFalse (body.Contains "Read it at") "the email carries no link"
                Expect.isFalse (body.Contains "insights/by-id") "and no host-less path either"
            }

            test "a permalink over a run that names no stored narrative links nowhere, and says so" {
                let world = World(publicBaseUrl = "https://reports.example.test")

                world.Producers.Register(
                    linkedRevenue "/unused"
                    |> ReportProducer.withPermalink "insights/by-id/{id}" "id"
                )
                |> expectOk

                let created =
                    (world.Api scopeA).CreateSubscription(subscriptionTo "test.linked")
                    |> run
                    |> expectOk

                match tickOnce world created with
                | SuccessWithWarning warning ->
                    Expect.stringContains warning "no stored narrative" "the warning says what is missing"
                | other -> failtestf "expected a success with a warning, got %A" other

                let body = world.Sink.Emails |> List.exactlyOne |> snd |> emailBody
                Expect.isFalse (body.Contains "Read it at") "the email carries no link"
            }

            test "a permalink route without its capture is refused where the producer is built" {
                Expect.throws
                    (fun () ->
                        permalinkedBrief (InMemoryNarrativeStore()) |> ignore

                        GroundedNarrativeProducer.fromLatest
                            "test.brief"
                            "Brief"
                            (InMemoryNarrativeStore())
                            briefTag
                            "brief"
                            "body"
                        |> ReportProducer.withPermalink "insights/latest" "id"
                        |> ignore)
                    "a route that does not carry {id} could name no stored narrative"
            }
        ]

        testList "534 — scope isolation (GP 4)" [

            test "a subscription created at one scope is invisible at another" {
                let world = World()

                let created =
                    (world.Api scopeA).CreateSubscription newSubscription |> run |> expectOk

                Expect.isEmpty ((world.Api scopeB).ListSubscriptions() |> run) "scope B lists nothing"

                Expect.isNone
                    (world.Subscriptions.Get(scopeB, created.Id) |> run)
                    "and cannot read scope A's record by id"
            }

            test "an operation naming another scope's id reports not-found, never someone else's data" {
                let world = World()

                let created =
                    (world.Api scopeA).CreateSubscription newSubscription |> run |> expectOk

                let apiB = world.Api scopeB

                Expect.equal
                    (apiB.DeleteSubscription created.Id |> run)
                    (Error(SubscriptionNotFound created.Id))
                    "delete refuses"

                Expect.equal
                    (apiB.RunSubscriptionNow created.Id |> run)
                    (Error(SubscriptionNotFound created.Id))
                    "run-now refuses"

                Expect.equal
                    (apiB.SetSubscriptionEnabled(created.Id, false) |> run)
                    (Error(SubscriptionNotFound created.Id))
                    "and so does pause — the same answer a genuinely absent id gets, so enumeration learns nothing"

                Expect.isSome
                    (world.Subscriptions.Get(scopeA, created.Id) |> run)
                    "and the subscription at scope A is untouched by all three"
            }

            test "a dispatch carrying another scope's context finds nothing and does nothing" {
                let world = World()

                let created =
                    (world.Api scopeA).CreateSubscription newSubscription |> run |> expectOk

                let result =
                    world.Handler.Execute(jobContext scopeB 1 (ReportSubscriptionJobHandler.encodePayload created.Id))
                    |> run

                Expect.equal result Success "the lookup is scoped to the dispatch context"
                Expect.isEmpty world.Sink.Emails "so nothing crossed the scope boundary"
            }

            test "the store writes into the scope it is told, not the one on the record" {
                let world = World()

                let forged = {
                    Id = "forged"
                    ScopeId = scopeB // a caller asserting someone else's scope
                    DisplayName = "Forged"
                    ProducerKey = "test.revenue"
                    Parameters = Map.empty
                    Schedule = "0 6 * * 1"
                    RecipientUserIds = [ "alice" ]
                    Format = Markdown
                    Enabled = true
                    LastRun = NeverRun
                    CreatedBy = "attacker"
                    CreatedAt = DateTimeOffset.UtcNow
                    Digest = None
                    TimeZone = None
                    Audience = None
                }

                let saved = world.Subscriptions.Save(scopeA, forged) |> run |> expectOk

                Expect.equal saved.ScopeId scopeA "the argument scope wins over the record's own field"
                Expect.isNone (world.Subscriptions.Get(scopeB, "forged") |> run) "nothing landed at the asserted scope"
                Expect.isSome (world.Subscriptions.Get(scopeA, "forged") |> run) "it landed where the caller was"
            }
        ]

        testList "534.C — the management gate" [

            test "the gate refuses every mutation and leaves the reads alone" {
                let world = World()

                let created =
                    (world.Api scopeA).CreateSubscription newSubscription |> run |> expectOk

                let denied =
                    world.Api scopeA
                    |> ReportSubscriptionApiHandler.withManagementGate (fun () -> async { return false })

                let expectDenied name result =
                    match result with
                    | Error(SubscriptionNotAuthorised reason) ->
                        Expect.equal
                            reason
                            ReportSubscriptionApiHandler.SubscriptionManagementDenied
                            $"{name} returns the shared refusal constant"
                    | other -> failtestf "%s: expected the management refusal, got %A" name other

                denied.CreateSubscription newSubscription |> run |> expectDenied "create"

                denied.UpdateSubscription(created.Id, newSubscription)
                |> run
                |> expectDenied "update"

                denied.SetSubscriptionEnabled(created.Id, false) |> run |> expectDenied "pause"
                denied.DeleteSubscription created.Id |> run |> expectDenied "delete"
                denied.RunSubscriptionNow created.Id |> run |> expectDenied "run-now"

                Expect.equal
                    (denied.ListSubscriptions() |> run |> List.length)
                    1
                    "listing is untouched — seeing whether reports work is the ordinary operator question"

                Expect.equal (denied.ListProducers() |> run |> List.length) 1 "and so is listing producers"

                Expect.isSome
                    (world.Subscriptions.Get(scopeA, created.Id) |> run)
                    "no refused mutation reached the store"
            }

            test "the gate is consulted per call, not snapshotted at construction" {
                let world = World()
                let mutable permitted = false

                let gated =
                    world.Api scopeA
                    |> ReportSubscriptionApiHandler.withManagementGate (fun () -> async { return permitted })

                Expect.isError (gated.CreateSubscription newSubscription |> run) "denied while the predicate says no"

                permitted <- true

                Expect.isOk
                    (gated.CreateSubscription newSubscription |> run)
                    "and permitted the moment it changes its mind — no restart, no rebuild"
            }
        ]

        testList "534.D — compose" [

            test "composing subscriptions without the seams they need fails loudly, naming all of them" {
                let world = World()

                let named =
                    try
                        ReportingCompose.withReportSubscriptions
                            [ "IJobScheduler"; "IDataObjectStore" ]
                            world.JobDeps
                            world.ApiDeps
                        |> ignore

                        failtest "a deployment missing a seam must not get a silently dead feature"
                    with ReportingCompose.ReportSubscriptionsNotComposable missing ->
                        missing

                Expect.equal
                    named
                    [ "IJobScheduler"; "IDataObjectStore" ]
                    "every missing seam is named at once — reporting them one restart at a time is the failure mode"

                let message = ReportingCompose.subscriptionDiagnostic [ "IJobScheduler" ]
                Expect.stringContains message "IJobScheduler" "the diagnostic names the seam"
                Expect.stringContains message "ServerConfig.JobScheduler" "and how to supply it"
            }

            test "composing with every seam present yields a handler and an API factory" {
                let world = World()

                let handler, apiFactory =
                    ReportingCompose.withReportSubscriptions [] world.JobDeps world.ApiDeps

                Expect.isNotNull (box handler) "the job handler is returned for registration"

                let api = apiFactory "operator" ResolvedScope.anonymous scopeA
                Expect.isEmpty (api.ListSubscriptions() |> run) "and the API factory produces a scoped handler"
            }

            test "a retry policy that differs between the two handlers is refused at compose" {
                let world = World()

                let mismatched = {
                    world.ApiDeps with
                        RetryPolicy = { retryPolicy with MaxAttempts = 7 }
                }

                Expect.throwsT<ReportingCompose.ReportSubscriptionsNotComposable>
                    (fun () -> ReportingCompose.withReportSubscriptions [] world.JobDeps mismatched |> ignore)
                    "the handler's terminal-failure judgement and the job's retry budget must be one value"
            }
        ]

        testList "a scheduled email can carry a digest of declared sections" [

            test "a digest naming a section the narrative does not declare is refused at create and at update" {
                let world = World()

                world.Producers.Register(narrated "test.narrated" (ref dailyNarrative) (ref "e1") (ref 0))
                |> expectOk

                let api = world.Api scopeA

                match
                    api.CreateSubscription(digested "test.narrated" (digestOf [ "summary"; "outlook" ] 500 []))
                    |> run
                    |> expectError
                with
                | DigestSectionUndeclared("outlook", declared) ->
                    Expect.equal declared [ "summary"; "risks"; "appendix" ] "the refusal names what is declared"
                | other -> failtestf "expected DigestSectionUndeclared, got %A" other

                let created =
                    api.CreateSubscription(digested "test.narrated" (digestOf [ "summary" ] 500 []))
                    |> run
                    |> expectOk

                Expect.equal created.Digest (digestOf [ "summary" ] 500 []) "a declared section is accepted and stored"

                match
                    api.UpdateSubscription(created.Id, digested "test.narrated" (digestOf [ "outlook" ] 500 []))
                    |> run
                    |> expectError
                with
                | DigestSectionUndeclared("outlook", _) -> ()
                | other -> failtestf "expected the update refused, got %A" other

                Expect.equal
                    (world.Subscriptions.Get(scopeA, created.Id) |> run |> Option.map _.Digest)
                    (Some(digestOf [ "summary" ] 500 []))
                    "the refused update changed nothing"
            }

            test "a digest no run can carry is refused, and a producer declaring no section admits no digest" {
                let world = World()

                world.Producers.Register(narrated "test.narrated" (ref dailyNarrative) (ref "e1") (ref 0))
                |> expectOk

                let create digest =
                    (world.Api scopeA).CreateSubscription digest |> run

                let invalid (digest: ReportDigest option) (says: string) =
                    match create (digested "test.narrated" digest) with
                    | Error(InvalidDigest reason) -> Expect.stringContains reason says $"refused: {reason}"
                    | other -> failtestf "expected InvalidDigest (%s), got %A" says other

                invalid (digestOf [] 500 []) "no section"
                invalid (digestOf [ "summary"; "summary" ] 500 []) "more than once"
                invalid (digestOf [ "summary" ] 0 []) "admits no text"

                invalid
                    (digestOf [ "summary" ] 500 [
                        {
                            ProducerKey = "test.absent"
                            SubjectPrefix = None
                        }
                    ])
                    "no producer is registered"

                invalid
                    (digestOf [ "summary" ] 500 [
                        {
                            ProducerKey = "test.narrated"
                            SubjectPrefix = Some " "
                        }
                    ])
                    "blank subject prefix"

                match
                    create {
                        newSubscription with
                            Digest = digestOf [ "summary" ] 500 []
                    }
                with
                | Error(DigestSectionUndeclared("summary", [])) -> ()
                | other -> failtestf "expected the revenue producer, declaring no section, to refuse; got %A" other
            }

            test
                "the digest carries the declared sections in order, figures as written; a table and a chart are pointers" {
                let gate = PermittingGate()

                let world =
                    World(
                        publicBaseUrl = "https://reports.example.test",
                        disclosure = ((gate :> VectorKnowledgeTypes.IFactDisclosureGate), "narrator")
                    )

                let resolves = ref 0

                world.Producers.Register(
                    narrated "test.narrated" (ref dailyNarrative) (ref "e1") resolves
                    |> ReportProducer.withReadAt "/insights/daily"
                )
                |> expectOk

                let created =
                    (world.Api scopeA)
                        .CreateSubscription(digested "test.narrated" (digestOf [ "risks"; "summary" ] 2000 []))
                    |> run
                    |> expectOk

                Expect.equal (tickOnce world created) Success "delivered"
                let email = world.Sink.Emails |> List.exactlyOne |> snd
                let body = emailBody email
                let html = emailHtml email

                Expect.stringContains body "Revenue = 1.2m" "the figure is as written"
                Expect.stringContains html "1.2m" "in the HTML too"
                Expect.isFalse (html.Contains "data-fact") "without its citation markup"
                Expect.isFalse (body.Contains "fact-revenue") "nor its fact id"

                Expect.isLessThan
                    (body.IndexOf "Stock is low")
                    (body.IndexOf "Sales rose")
                    "the sections are in the digest's order, not the narrative's"

                Expect.isFalse (body.Contains "Methodology") "a section the digest does not name is left out"
                Expect.isFalse (body.Contains "North") "a table's cells never leave"

                Expect.stringContains
                    body
                    "A table is in the full report: read it there (https://reports.example.test/insights/daily)"
                    "a table becomes one line pointing to the report"

                Expect.stringContains body "A chart or component is in the full report" "and so does a chart"
                Expect.stringContains body "Read it at https://reports.example.test/insights/daily" "the link stays"

                Expect.equal
                    gate.Surfaces
                    [ VectorKnowledgeTypes.FactEmail ]
                    "the figures were checked at the email surface"

                Expect.equal resolves.Value 1 "the digest is drawn from the producer's own resolve: no further call"
            }

            test "the cap cuts at an element boundary and says so, never through a figure" {
                let gate = PermittingGate()

                let world =
                    World(disclosure = ((gate :> VectorKnowledgeTypes.IFactDisclosureGate), "narrator"))

                world.Producers.Register(narrated "test.narrated" (ref dailyNarrative) (ref "e1") (ref 0))
                |> expectOk

                // Room for the title and the risks section, and not for the
                // paragraph that carries the figure.
                let risksOnly =
                    Narrative.NarrativePlaintext.render {
                        dailyNarrative with
                            Sections = dailyNarrative.Sections |> List.filter (fun s -> s.Id = "risks")
                    }

                let created =
                    (world.Api scopeA)
                        .CreateSubscription(
                            digested "test.narrated" (digestOf [ "risks"; "summary" ] (risksOnly.Length + 20) [])
                        )
                    |> run
                    |> expectOk

                Expect.equal (tickOnce world created) Success "delivered"
                let body = world.Sink.Emails |> List.exactlyOne |> snd |> emailBody

                Expect.stringContains body "Stock is low in the north." "what fits is carried whole"
                Expect.isFalse (body.Contains "Sales rose") "the element that does not fit is left out whole"
                Expect.isFalse (body.Contains "1.2") "no part of its figure leaves"
                Expect.stringContains body "The digest is shortened here" "and the digest says it was cut"
            }

            test "a narrative published with claims withheld says so in the digest and points to the report" {
                let world =
                    World(disclosure = ((PermittingGate() :> VectorKnowledgeTypes.IFactDisclosureGate), "narrator"))

                let withheld = {
                    dailyNarrative with
                        Sections =
                            dailyNarrative.Sections
                            @ [
                                {
                                    Id = GroundedRepairSummary.WithheldSectionId
                                    Heading = "Withheld claims"
                                    Subheading = None
                                    Elements = [
                                        Narrative.NarrativeElement.BulletList [
                                            [ Narrative.InlineSpan.Text "A claim about margins." ]
                                            [ Narrative.InlineSpan.Text "A claim about stock." ]
                                        ]
                                    ]
                                }
                            ]
                }

                world.Producers.Register(narrated "test.narrated" (ref withheld) (ref "e1") (ref 0))
                |> expectOk

                let created =
                    (world.Api scopeA).CreateSubscription(digested "test.narrated" (digestOf [ "risks" ] 2000 []))
                    |> run
                    |> expectOk

                tickOnce world created |> ignore
                let body = world.Sink.Emails |> List.exactlyOne |> snd |> emailBody

                Expect.stringContains
                    body
                    "'Daily trading' was published with 2 claim(s) withheld; the full report lists them."
                    "the digest says claims were withheld"

                Expect.isFalse (body.Contains "A claim about") "and carries none of them"
            }

            test
                "a further narrative is included only when it has published since the last delivery, and sets the subject" {
                let gate = PermittingGate()

                let world =
                    World(disclosure = ((gate :> VectorKnowledgeTypes.IFactDisclosureGate), "narrator"))

                let mainEdition = ref "daily-1"
                let movesEdition = ref "moves-1"

                let moves = {
                    dailyNarrative with
                        Title = "What moved"
                        Sections = [
                            {
                                Id = "moves"
                                Heading = "Moves"
                                Subheading = None
                                Elements = [
                                    Narrative.NarrativeElement.Paragraph [
                                        Narrative.InlineSpan.Text "Footfall fell in the east."
                                    ]
                                ]
                            }
                        ]
                }

                world.Producers.Register(narrated "test.narrated" (ref dailyNarrative) mainEdition (ref 0))
                |> expectOk

                world.Producers.Register(narrated "test.moves" (ref moves) movesEdition (ref 0))
                |> expectOk

                let created =
                    (world.Api scopeA)
                        .CreateSubscription(
                            digested
                                "test.narrated"
                                (digestOf [ "risks" ] 2000 [
                                    {
                                        ProducerKey = "test.moves"
                                        SubjectPrefix = Some "Moved:"
                                    }
                                ])
                        )
                    |> run
                    |> expectOk

                let lastEmail () = world.Sink.Emails |> List.last |> snd

                Expect.equal (tickOnce world created) Success "the first delivery"

                Expect.stringContains
                    (emailBody (lastEmail ()))
                    "Footfall fell in the east."
                    "a new further narrative is included"

                Expect.stringStarts (emailSubject (lastEmail ())) "Moved: " "and sets the subject's prefix"

                // Nothing new from the subscription's own producer: a skip,
                // whatever the further narrative holds.
                match tickOnce world created with
                | SuccessWithWarning reason -> Expect.stringContains reason "skipped" "a skip"
                | other -> failtestf "expected a skip, got %A" other

                mainEdition.Value <- "daily-2"
                Expect.equal (tickOnce world created) Success "a new edition is delivered"
                Expect.equal (List.length world.Sink.Emails) 2 "once"

                Expect.isFalse
                    ((emailBody (lastEmail ())).Contains "Footfall")
                    "the further narrative delivered last time is not included again, across the skip"

                Expect.isFalse ((emailSubject (lastEmail ())).StartsWith "Moved:") "and does not set the subject"

                mainEdition.Value <- "daily-3"
                movesEdition.Value <- "moves-2"
                Expect.equal (tickOnce world created) Success "delivered"
                Expect.stringContains (emailBody (lastEmail ())) "Footfall" "a new publication of it is included again"
            }

            test "with no digest, every byte of the send is the pointer email's" {
                let world = World()

                let created =
                    (world.Api scopeA).CreateSubscription newSubscription |> run |> expectOk

                Expect.isNone created.Digest "no digest declared"

                Expect.equal (tickOnce world created) Success "delivered"
                let email = world.Sink.Emails |> List.exactlyOne |> snd
                let objectKey = ReportSubscription.artefactObjectId created.Id

                // The send as the pointer email was before digests existed,
                // spelled out byte for byte.
                let expected =
                    String.concat Environment.NewLine [
                        "Your scheduled report 'Monday revenue' is ready."
                        ""
                        "Format : md"
                        $"Stored : {objectKey} (version 1)"
                        ""
                        "Retrieve it through your deployment's report history."
                        ""
                    ]

                Expect.equal
                    email.Content
                    (InlineEmail("Monday revenue — scheduled report", expected, None))
                    "the subject and the body, with no HTML part"

                Expect.equal email.Recipients (RecipientId.ofUserIds [ "alice" ]) "the recipients"

                Expect.equal email.CorrelationId (Some $"report-subscription:{created.Id}:1") "the correlation id"

                let version =
                    world.Artefacts.ListVersions(scopeA, objectKey) |> run |> List.exactlyOne

                Expect.equal
                    (version.Metadata |> Map.keys |> List.ofSeq |> List.sort)
                    [ "displayName"; "format"; "mimeType"; "producerKey"; "subscriptionId" ]
                    "and the artefact records exactly what it recorded"
            }
        ]
        testList "a subscription can be addressed to an audience" [
            test "the audience is read at each send: a member removed stops receiving, one added starts" {
                let directory = EditableDirectory()
                directory.SetGroup("g-board", [ "ann"; "ben" ])
                directory.SetAddress("ann", "ann@board.example")
                directory.SetAddress("ben", "ben@board.example")
                directory.SetAddress("cat", "cat@board.example")
                let world, reading = audienceWorld directory None

                let created = (world.Api scopeA).CreateSubscription(toBoard []) |> run |> expectOk
                Expect.equal (tickOnce world created) Success "the first send succeeds"

                directory.SetGroup("g-board", [ "ann"; "cat" ])
                Expect.equal (tickOnce world created) Success "the second send succeeds"

                Expect.equal
                    (reading ()).Reached
                    [
                        [ "ann@board.example"; "ben@board.example" ]
                        [ "ann@board.example"; "cat@board.example" ]
                    ]
                    "each send reached the group as the directory had it then"

                Expect.equal directory.Reads 2 "and the directory was read once per send, never cached"

                Expect.isNone
                    (ToolUp.Platform.Jobs.RunScopedAddresses.tryEmail (RecipientId.User(UserId "ann"), scopeA))
                    "and the addresses were gone when the send returned"
            }

            test "a nested group's members are readers, and a reader reached twice is sent one email" {
                let directory = EditableDirectory()
                directory.SetGroup("g-board", [ "ann"; "group:g-chairs" ])
                directory.SetGroup("g-chairs", [ "dan"; "ann" ])
                directory.SetAddress("ann", "ann@board.example")
                directory.SetAddress("dan", "dan@board.example")
                let world, reading = audienceWorld directory None

                let created = (world.Api scopeA).CreateSubscription(toBoard []) |> run |> expectOk
                Expect.equal (tickOnce world created) Success "the send succeeds"

                Expect.equal
                    (reading ()).Reached
                    [ [ "ann@board.example"; "dan@board.example" ] ]
                    "the nested group's member is reached, and a member of both groups once"

                let audit = world.Audit.Last |> Option.get
                Expect.equal audit.Audience (Some "board") "the audit row names the audience"
                Expect.equal audit.DeliveredTo 2 "and counts who it reached"
            }

            test "a directory that cannot be read sends nothing, retries, and tells only the operational recipients" {
                let directory = EditableDirectory()
                directory.SetGroup("g-board", [ "ann" ])
                directory.SetAddress("ann", "ann@board.example")
                directory.Failing <- true
                let world, reading = audienceWorld directory None

                let created =
                    (world.Api scopeA).CreateSubscription(toBoard [ "ops" ]) |> run |> expectOk

                let payload = ReportSubscriptionJobHandler.encodePayload created.Id

                match world.Handler.Execute(jobContext scopeA 1 payload) |> run with
                | TransientFailure reason ->
                    Expect.stringContains reason "could not be read" "the failure names the directory"
                | other -> failtestf "expected a retry, got %A" other

                Expect.isEmpty world.Sink.Sent "nothing was sent: there is no fallback list"

                Expect.isError
                    (world.Artefacts.Get(scopeA, ReportSubscription.artefactObjectId created.Id)
                     |> run)
                    "and nothing was rendered or stored"

                match world.Handler.Execute(jobContext scopeA retryPolicy.MaxAttempts payload) |> run with
                | PermanentFailure _ -> ()
                | other -> failtestf "expected the last attempt to fail for good, got %A" other

                let told = world.Sink.Emails |> List.collect (fun (_, email) -> email.Recipients)

                Expect.equal
                    told
                    [ RecipientId.User(UserId "ops") ]
                    "the failure notice went to the operational recipient alone"

                Expect.isFalse
                    ((reading ()).Reached |> List.concat |> List.contains "ann@board.example")
                    "and never reached the audience"

                let audit = world.Audit.Last |> Option.get
                Expect.isTrue audit.Terminal "the audit row records the terminal failure"
                Expect.equal audit.Audience (Some "board") "against the audience"
            }

            test "with no operational recipients, a failure is on the job and the audit row only" {
                let directory = EditableDirectory()
                directory.Failing <- true
                let world, _ = audienceWorld directory None

                let created = (world.Api scopeA).CreateSubscription(toBoard []) |> run |> expectOk

                let result =
                    world.Handler.Execute(
                        jobContext
                            scopeA
                            retryPolicy.MaxAttempts
                            (ReportSubscriptionJobHandler.encodePayload created.Id)
                    )
                    |> run

                Expect.isTrue (result.IsPermanentFailure) "the run failed for good"
                Expect.isEmpty world.Sink.Sent "and nobody was emailed"
                Expect.isTrue (world.Audit.Last |> Option.get).Terminal "the audit row is the record"
            }

            test "an empty audience sends nothing and says so" {
                let directory = EditableDirectory()
                directory.SetGroup("g-board", [])
                let world, _ = audienceWorld directory None

                let created =
                    (world.Api scopeA).CreateSubscription(toBoard [ "ops" ]) |> run |> expectOk

                match tickOnce world created with
                | SuccessWithWarning warning ->
                    Expect.stringContains warning "no members" "the warning names the empty audience"
                | other -> failtestf "expected a warning, got %A" other

                Expect.isEmpty world.Sink.Sent "nothing was sent"
            }

            test "an address book that lends nothing reaches nobody, and the run says so" {
                let directory = EditableDirectory()
                directory.SetGroup("g-board", [ "ann" ])
                directory.SetAddress("ann", "ann@board.example")
                // The stub knows only its own contacts, as a deployment's
                // own book that does not read the lent addresses would.
                let world = World(audiences = boardAudiences directory)

                let created = (world.Api scopeA).CreateSubscription(toBoard []) |> run |> expectOk

                Expect.isTrue (tickOnce world created).IsPermanentFailure "the run failed rather than sending elsewhere"
                Expect.isEmpty world.Sink.Sent "and nothing was sent"
            }

            test "no member's address is persisted" {
                let directory = EditableDirectory()
                directory.SetGroup("g-board", [ "ann" ])
                directory.SetAddress("ann", "ann@board.example")
                let written = ResizeArray<string * byte[]>()
                let world, _ = audienceWorld directory (Some written)

                let created = (world.Api scopeA).CreateSubscription(toBoard []) |> run |> expectOk
                Expect.equal (tickOnce world created) Success "the send succeeds"

                Expect.isNonEmpty written "the run wrote its artefact and its outcome"

                for name, bytes in written do
                    Expect.isFalse
                        ((Encoding.UTF8.GetString bytes).Contains "ann@board.example")
                        $"blob {name} holds no member's address"

                Expect.isFalse
                    ((sprintf "%A" world.Audit.Entries).Contains "ann@board.example")
                    "nor does the audit payload"

                let after = world.Subscriptions.Get(scopeA, created.Id) |> run |> Option.get

                match after.LastRun with
                | RunSucceeded(_, _, _, reached) -> Expect.equal reached 1 "the run records the count it reached"
                | other -> failtestf "expected RunSucceeded, got %A" other

                Expect.equal (after.Audience |> Option.map _.Role) (Some "board") "beside the audience it was sent to"
            }

            test "exactly one of recipients and an audience, refused at create and at update" {
                let directory = EditableDirectory()
                directory.SetGroup("g-board", [ "ann" ])
                let world, _ = audienceWorld directory None
                let api = world.Api scopeA

                let both = {
                    toBoard [] with
                        RecipientUserIds = [ "alice" ]
                }

                Expect.equal (api.CreateSubscription both |> run |> expectError) RecipientsAndAudience "both, at create"

                let neither = {
                    newSubscription with
                        RecipientUserIds = []
                }

                Expect.equal (api.CreateSubscription neither |> run |> expectError) NoRecipients "neither, at create"

                let created = api.CreateSubscription newSubscription |> run |> expectOk

                Expect.equal
                    (api.UpdateSubscription(created.Id, both) |> run |> expectError)
                    RecipientsAndAudience
                    "both, at update"

                let toAudience = api.UpdateSubscription(created.Id, toBoard []) |> run |> expectOk
                Expect.isEmpty toAudience.RecipientUserIds "a subscription moved to an audience names no recipients"

                let unmapped = {
                    toBoard [] with
                        Audience =
                            Some {
                                Role = "auditors"
                                OperationalRecipientUserIds = []
                            }
                }

                match api.CreateSubscription unmapped |> run |> expectError with
                | UnknownAudience("auditors", _) -> ()
                | other -> failtestf "expected the unmapped role refused, got %A" other
            }

            test "an audience is refused where no audience directory is composed, naming the seam" {
                let world = World()

                match (world.Api scopeA).CreateSubscription(toBoard []) |> run |> expectError with
                | UnknownAudience("board", reason) ->
                    Expect.stringContains reason "IAudienceDirectory" "the refusal names the seam to compose"
                | other -> failtestf "expected the audience refused, got %A" other
            }

            test "the job and the API are composed with one audience reading" {
                let directory = EditableDirectory()
                let world, _ = audienceWorld directory None

                let named =
                    try
                        ReportingCompose.withReportSubscriptions [] world.JobDeps {
                            world.ApiDeps with
                                Audiences = None
                        }
                        |> ignore

                        failtest "two audience readings must not compose"
                    with ReportingCompose.ReportSubscriptionsNotComposable missing ->
                        missing

                Expect.stringContains (String.concat " " named) "SubscriptionAudiences" "the refusal names the seam"
            }

            test "a lent address answers in the scope it was lent for, during the send, and nowhere else" {
                let book =
                    ToolUp.Platform.Jobs.NotificationAddressBook.BlobBackedNotificationAddressBook(
                        ToolUp.Platform.Testing.Fakes.standardBlobStorage (),
                        None
                    )
                    :> INotificationAddressBook

                let ann = RecipientId.User(UserId "ann")

                let lent =
                    Map [
                        "ann",
                        {
                            Address = "ann@board.example"
                            DisplayName = None
                        }
                    ]

                let inScope, otherScope =
                    ToolUp.Platform.Jobs.RunScopedAddresses.within
                        scopeA
                        lent
                        (async {
                            let! inScope = book.ResolveEmail(ann, scopeA)
                            let! otherScope = book.ResolveEmail(ann, scopeB)
                            return inScope, otherScope
                        })
                    |> run

                Expect.equal
                    (inScope |> Option.map _.Address)
                    (Some "ann@board.example")
                    "the blob-backed book reads the lent address"

                Expect.isNone otherScope "but not in another scope"
                Expect.isNone (book.ResolveEmail(ann, scopeA) |> run) "and not after the send"
            }

            test "a subscription stored before audiences existed reads back unchanged" {
                let world = World()

                let created =
                    (world.Api scopeA).CreateSubscription newSubscription |> run |> expectOk

                // The stored-before shape: the same record with no `Audience`
                // member at all, as every subscription saved earlier is.
                let blob = $"{ReportSubscription.StorePrefix}/{scopeA}/{created.Id}.json"

                let stored =
                    world.Blobs.Download(ScopeKey.PlatformContainer, blob) |> run |> expectOk

                let node = Text.Json.Nodes.JsonNode.Parse(Encoding.UTF8.GetString stored).AsObject()
                Expect.isTrue (node.Remove "Audience") "the current shape carries the member"

                world.Blobs.Upload(ScopeKey.PlatformContainer, blob, Encoding.UTF8.GetBytes(node.ToJsonString()))
                |> run
                |> expectOk
                |> ignore

                let readBack = world.Subscriptions.Get(scopeA, created.Id) |> run |> Option.get

                Expect.equal
                    readBack
                    created
                    "the stored-before record reads back unchanged, delivering to its recipients"
            }

            test "the operator panel names an audience subscription's role, not a count of no recipients" {
                let directory = EditableDirectory()
                directory.SetGroup("g-board", [ "ann" ])
                let world, _ = audienceWorld directory None
                let api = world.Api scopeA
                api.CreateSubscription(toBoard []) |> run |> expectOk |> ignore
                api.CreateSubscription newSubscription |> run |> expectOk |> ignore

                let contributor =
                    ReportSubscriptionsContributor(world.Subscriptions, world.Producers, scopeA)
                    :> IDevDiagnosticsContributor

                let _, payload = contributor.Contribute() |> run

                let rows =
                    (Text.Json.JsonSerializer.SerializeToNode payload).["subscriptions"].AsArray()
                    |> Seq.map (fun row -> row.ToJsonString())
                    |> List.ofSeq

                let audienceRow = rows |> List.find _.Contains("\"audience\":\"board\"")

                Expect.stringContains audienceRow "\"recipients\":null" "an audience row carries no recipient count"

                let namedRow = rows |> List.find _.Contains("\"audience\":null")

                Expect.stringContains
                    namedRow
                    $"\"recipients\":{List.length newSubscription.RecipientUserIds}"
                    "a named-recipient row still counts them"
            }
        ]
    ]

// ─── A refused subscription delete is reported ───────────────────────
//
// `IBlobStorage.Delete` answers `Ok` on a missing blob, so an `Error` is a
// refusal: the subscription record is still there and keeps being listed
// (and is what re-registers its job on the next save). `Delete` has no
// failure channel, so the store raises; the API handler answers it as it
// answers a refused save, `SubscriptionStorageFailure`.

let phase971Tests =
    testList "Phase 971 - Reporting" [
        test "the store's Delete raises when the subscription delete is refused, and the subscription is still listed" {
            let refusing = ref false
            let world = World(refuseSubscriptionDeletes = refusing)
            let api = world.Api scopeA
            let created = api.CreateSubscription newSubscription |> run |> expectOk
            refusing.Value <- true

            match Async.Catch(world.Subscriptions.Delete(scopeA, created.Id)) |> run with
            | Choice1Of2() -> failtest "a refused delete must not read as done"
            | Choice2Of2 _ -> ()

            Expect.isSome (world.Subscriptions.Get(scopeA, created.Id) |> run) "the record is still at rest"

            Expect.contains (world.Subscriptions.List scopeA |> run |> List.map _.Id) created.Id "and still listed"
        }

        test "DeleteSubscription answers SubscriptionStorageFailure when the delete is refused" {
            let refusing = ref false
            let world = World(refuseSubscriptionDeletes = refusing)
            let api = world.Api scopeA
            let created = api.CreateSubscription newSubscription |> run |> expectOk
            refusing.Value <- true

            match api.DeleteSubscription created.Id |> run |> expectError with
            | SubscriptionStorageFailure _ -> ()
            | other -> failtestf "expected SubscriptionStorageFailure, got %A" other

            Expect.contains
                (api.ListSubscriptions() |> run |> List.map _.Id)
                created.Id
                "the subscription is still listed, so the caller had to be told"
        }
    ]