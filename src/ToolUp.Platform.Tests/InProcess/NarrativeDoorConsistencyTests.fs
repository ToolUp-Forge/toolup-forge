// SPDX-License-Identifier: Apache-2.0
// Copyright (c) Andrew J. Willshire / ToolUp Analytics Ltd (UK)

/// Every read-time door a narrative leaves by, given the same narrative and the
/// same reader, withholds the same citations under the same policies with the
/// same marker. One family runs the narrative through every door and compares
/// what each served, so a door whose rule drifts from the others turns it red.
///
/// The doors: the report API, the scheduled report's file and its e-mail
/// digest, the chart export bundle, the reporting AI tool in the turn and as a
/// background job, the published page (latest and by id), and the assistant's
/// `get_narrative` and `get_narrative_section` (with `list_narratives`, which
/// lists a narrative whatever it withholds and serves no figure). The rule they
/// share is stated in `docs/platform/grounded-narratives.md`, "One withholding
/// rule".
module ToolUp.Platform.Tests.InProcess.NarrativeDoorConsistencyTests

open System
open System.Collections.Concurrent
open System.Net
open System.Text
open System.Text.Json
open System.Text.RegularExpressions
open Expecto
open Microsoft.AspNetCore.Http
open Microsoft.Extensions.DependencyInjection
open ToolUp.Platform
open ToolUp.Platform.BlobStorage
open ToolUp.Platform.Narrative
open ToolUp.Platform.VectorKnowledgeTypes
open ToolUp.Platform.Scope
open ToolUp.Platform.Scope.StorageScopeResolver
open ToolUp.Platform.Infra
open ToolUp.Platform.Config
open ToolUp.Platform.Jobs
open ToolUp.Platform.Compose
open ToolUp.Platform.Grounding
open ToolUp.AI
open ToolUp.Facts
open ToolUp.PublicRendering
open ToolUp.Reporting
open ToolUp.Reporting.IReportTemplateStore
open ToolUp.Reporting.ReportingAITools
open ToolUp.Platform.Tests.Contracts.InMemoryBlobStorage

module Views = ToolUp.Platform.Tests.InProcess.NarrativeViewCitationTests

// ─── The narrative and what a door served of it ─────────────────────

/// The one reader every door serves.
let private reader = "reader"

/// One figure of the narrative: its label, the value it states and the
/// reference it cites, if any. Each sits in its own paragraph.
type private Figure = {
    Label: string
    Value: string
    Reference: string option
}

let private narrativeOf (figures: Figure list) : NarrativeDocument = {
    Title = "Door consistency"
    Subtitle = None
    Sections = [
        {
            Id = "s1"
            Heading = "Results"
            Subheading = None
            Elements =
                figures
                |> List.map (fun f ->
                    Paragraph [ InlineSpan.Text "The figure was "; Metric(f.Label, f.Value, f.Reference) ])
        }
    ]
    Provenance = None
    Lang = None
    CanonicalUrl = None
}

/// What a door served in place of one figure.
type private Shown =
    /// The value itself.
    | Served
    /// The marker naming this policy.
    | Marked of policyRef: string
    /// Neither the value nor a marker.
    | Lost

/// What one door served of the narrative: each figure by its label, and the
/// `(reference, policyRef)` entries of its "Withheld values" note, sorted.
type private Observation = {
    Figures: Map<string, Shown>
    Named: (string * string) list
}

/// `text` with markup and the renderers' escapes removed: HTML tags and
/// comments, entities, Markdown's bold markers and backslash escapes.
let private plain (text: string) : string =
    WebUtility
        .HtmlDecode(Regex.Replace(text, "<[^>]*>", " "))
        .Replace("**", "")
        .Replace("\\_", "_")
        .Replace("\\*", "*")
        .Replace("\\\\", "\\")

let private noteEntry =
    Regex(@"(?:Fact|Citation) (\S+) — computed, but not disclosable under policy (\S+?)\.(?=\s|$)")

/// What `served` (a door's served text) shows of each of `figures`.
let private observe (figures: Figure list) (served: string) : Observation =
    let text = plain served

    let shown (figure: Figure) =
        if text.Contains figure.Value then
            Served
        else
            let marker =
                Regex.Match(text, Regex.Escape figure.Label + @"\s*=?\s*\[not disclosable under policy ([^\]]+)\]")

            if marker.Success then
                Marked marker.Groups[1].Value
            else
                Lost

    {
        Figures = figures |> List.map (fun f -> f.Label, shown f) |> Map.ofList
        Named =
            noteEntry.Matches text
            |> Seq.map (fun m -> m.Groups[1].Value, m.Groups[2].Value)
            |> List.ofSeq
            |> List.sort
    }

/// Everything a holder of `document` can read of it: its Markdown, which draws
/// no chart, and each chart's props.
let private inFull (document: NarrativeDocument) : string =
    let charts =
        ChartExportBundle.blocks document
        |> List.collect (fun block -> Map.toList block.Props)
        |> List.map (fun (key, value) -> $"{key}: {value}")

    String.concat "\n" (NarrativeMarkdown.render document :: charts)

/// A renderer handed the narrative itself, as the Word renderer is, that
/// writes out everything it was handed.
let private structuralRenderer: IReportRenderer =
    { new IReportRenderer with
        member _.SupportedFormats = [ TemplateFormat.Markdown ]
        member _.Name = "InFull"

        member _.Render(_, values) = async {
            return
                values
                |> Map.toList
                |> List.map (fun (_, value) ->
                    match value with
                    | NarrativeValue document -> inFull document
                    | other -> failtestf "expected the narrative itself, got %A" other)
                |> String.concat "\n"
                |> Encoding.UTF8.GetBytes
                |> Ok
        }
      interface IStructuralNarrativeRenderer with
          member _.StructuralNarrativeFormats = [ TemplateFormat.Markdown ]
    }

// ─── The gate a reading composes ────────────────────────────────────

/// The gate a deployment composed for a reading.
type private Composed =
    /// None: every door withholds every citation under `no-disclosure-gate`.
    | NoGate
    /// A gate that withholds each reference in the map under its policy and
    /// admits every other citation.
    | Preset of Map<string, string>
    /// A real composed gate.
    | Real of ICitationDisclosureGate

let private preset (restricted: Map<string, string>) : ICitationDisclosureGate =
    { new ICitationDisclosureGate with
        member _.Disclose(_, _, _, citations) =
            citations
            |> List.map (fun citation ->
                citation,
                match restricted.TryFind(NarrativeFacts.CitationRef.render citation) with
                | Some policyRef -> CitationVerdict.Withheld policyRef
                | None -> CitationVerdict.Disclosable)
            |> Map.ofList
            |> async.Return
    }

/// `gate`, recording the principal and surface of every question.
let private recording (asked: ConcurrentQueue<string * FactEgressSurface>) (gate: ICitationDisclosureGate) =
    { new ICitationDisclosureGate with
        member _.Disclose(scope, principal, surface, citations) =
            asked.Enqueue((principal, surface))
            gate.Disclose(scope, principal, surface, citations)
    }

/// One reading: the narrative, the scope it lives in and is judged in, and
/// the gate the door is given (`None`: none composed).
type private Reading = {
    Document: NarrativeDocument
    Storage: StorageScope
    Gate: ICitationDisclosureGate option
    /// The reader's `Accept-Language`; `None`: the read carries no locale.
    AcceptLanguage: string option
    /// What the deployment composes besides the gate: its translations, its
    /// locale resolver, the fact tier's lineage heads.
    Deployment: IServiceCollection -> unit
    /// The renderers a report door composes.
    Renderers: unit -> RendererRegistry.RendererRegistry
}

/// A reading of `document` in `storage` under `gate`, carrying no locale, by
/// a deployment that composes nothing else.
let private readingOf (document: NarrativeDocument) (storage: StorageScope) (gate: ICitationDisclosureGate option) = {
    Document = document
    Storage = storage
    Gate = gate
    AcceptLanguage = None
    Deployment = ignore
    Renderers = ReportingCompose.buildDefaultRegistry
}

let private scopeOf (reading: Reading) : ResolvedScope =
    ScopeResolution.ofStorageScope reading.Storage

let private storageFor (scopeId: string) : StorageScope = {
    ScopeId = scopeId
    Container = "container-" + scopeId
    Persist = true
}

let private withGate (gate: ICitationDisclosureGate option) (s: IServiceCollection) =
    gate
    |> Option.iter (fun g -> s.AddSingleton<ICitationDisclosureGate>(g) |> ignore)

/// The services a door with no services of its own resolves its reader's
/// wording over: what the reading's deployment composes.
let private deploymentOf (reading: Reading) : IServiceProvider =
    let s = ServiceCollection()
    reading.Deployment s
    s.BuildServiceProvider() :> IServiceProvider

/// The reader, as a door's caller resolves it.
let private readerAccess (reading: Reading) : AccessContext =
    AccessContexts.forSubject (TeamMember(reader, reading.Storage.ScopeId))

/// The wording a door's caller resolves for the reader of `reading`.
let private readerWording (reading: Reading) : NarrativeNoteWording =
    NarrativeNoteWording.forReader (deploymentOf reading) (readerAccess reading) reading.AcceptLanguage

// ─── Shared report fixtures ─────────────────────────────────────────

let private templateId = "door"

let private template: ReportTemplate = {
    Id = templateId
    DisplayName = "Door"
    Format = TemplateFormat.Markdown
    Body = Encoding.UTF8.GetBytes "# Door\n\n{{body}}\n"
    Placeholders = [
        {
            Key = "body"
            DisplayName = "Body"
            Kind = PlaceholderKind.Text
            Required = true
        }
    ]
    Version = 1
}

let private templates =
    { new IReportTemplateStore with
        member _.List _ = async.Return [ template ]

        member _.Get(_, id) =
            async.Return(if id = templateId then Some template else None)

        member _.Save(_, _, t) = async.Return(Ok t)
        member _.Delete(_, _, _) = async.Return(Ok())
    }

let private noAudit: ReportApiHandler.AuditOnRender = fun _ -> async.Return()

let private silentChannel =
    { new INotificationChannel with
        member _.Publish(_, _) = async.Return()
        member _.Subscribe(_, _) = async.Return(Guid.NewGuid())
        member _.Unsubscribe _ = async.Return()
    }

// ─── The doors ──────────────────────────────────────────────────────

/// When what a door serves carries or draws a chart's series, rather than a
/// line of text in the chart's place.
type private ChartCarriage =
    | Always
    /// Only where the composed renderer takes the narrative itself.
    | WithStructuralRenderer
    | Never

/// A read-time door: the surfaces its read judges at (the scheduled report's
/// one run judges its file and its digest), whether its served text carries
/// the "Withheld values" note, and the read, answering the served text and
/// the typed `(reference, policyRef)` entries it carries, if any.
type private Door = {
    Name: string
    Surfaces: FactEgressSurface list
    CarriesNote: bool
    /// Whether the door reads for a reader whose locale it holds; a scheduled
    /// run reads for none, in the deployment's default locale.
    ReadsLocale: bool
    /// Whether what the door serves carries or draws a chart's series.
    Charts: ChartCarriage
    Read: Reading -> Async<string * (string * string) list option>
}

/// The report API: a render of a template whose placeholder is the narrative.
let private reportApi (reading: Reading) = async {
    let storeBlob: ReportApiHandler.StoreBlob = fun _ _ _ -> async.Return(Ok("blob", 1))
    let registry = reading.Renderers()

    let api =
        match reading.Gate with
        | Some gate ->
            ReportApiHandler.createWithDisclosureGate
                (readerWording reading)
                gate
                reader
                templates
                registry
                storeBlob
                noAudit
                ReportApiConfig.defaults
                (scopeOf reading)
        | None ->
            ReportApiHandler.create
                (readerWording reading)
                reader
                templates
                registry
                storeBlob
                noAudit
                ReportApiConfig.defaults
                reading.Storage.ScopeId

    match! api.Render(templateId, Map.ofList [ "body", NarrativeValue reading.Document ]) with
    | Ok(RenderedInline(bytes, _)) -> return Encoding.UTF8.GetString bytes, None
    | other -> return failtestf "the report API: expected an inline render, got %A" other
}

/// A sink recording every e-mail it is handed.
type private RecordingSink() =
    let sent = ConcurrentQueue<NotificationEnvelope>()
    member _.Sent = List.ofSeq sent

    interface INotificationSink with
        member _.Kind = NotificationKind.SinkKind.Email
        member _.Provider = "Recording"

        member _.Send(_, envelope) = async {
            sent.Enqueue envelope
            return SinkResult.Delivered None
        }

let private addressBook =
    { new INotificationAddressBook with
        member _.ResolveEmail(recipient, _) = async {
            return
                Some {
                    Address = $"{RecipientId.toAuditString recipient}@example.test"
                    DisplayName = None
                }
        }

        member _.ResolvePhone(_, _) = async { return None }
        member _.ResolvePushTokens(_, _) = async { return [] }
        member _.ResolveWhatsApp(_, _) = async { return None }
    }

/// One run of a subscription to the narrative, with a digest of its section,
/// through the scheduled report's job handler under the reading's scope:
/// the file it stored and the text of the e-mail it sent.
let private scheduledRun (reading: Reading) = async {
    let blobs = InMemoryBlobStorage() :> IBlobStorage
    let subscriptions = ReportSubscriptionStore.create blobs

    let artefacts =
        ToolUp.Platform.Infra.DataObjectStore.DataObjectStore(blobs) :> IDataObjectStore

    let producers = ReportProducerRegistry()

    ReportProducer.create "doors.narrated" "Narrated" [] (fun _ _ -> async {
        ReportProducerRun.narrative reading.Document

        return
            Ok {
                TemplateId = templateId
                Values = Map.ofList [ "body", NarrativeValue reading.Document ]
                FileNameStem = None
            }
    })
    |> ReportProducer.withSections [ "s1" ]
    |> producers.Register
    |> ignore

    let sink = RecordingSink()

    let deps: ReportSubscriptionJobDeps = {
        Subscriptions = subscriptions
        Producers = producers
        Templates = templates
        Renderers = reading.Renderers()
        Artefacts = artefacts
        AddressBook = addressBook
        Sink = sink
        Audit = fun _ -> async.Return()
        Config = ReportApiConfig.defaults
        RetryPolicy = {
            JobRetryPolicy.defaults with
                MaxAttempts = 1
        }
        Disclosure = reading.Gate |> Option.map (fun gate -> gate, reader)
        PublicBaseUrl = None
        Audiences = None
        NoteWording = NarrativeNoteWording.forDeployment (deploymentOf reading)
    }

    let scopeId = reading.Storage.ScopeId

    let subscription: ReportSubscription = {
        Id = "doors-" + Guid.NewGuid().ToString "N"
        ScopeId = scopeId
        DisplayName = "Doors"
        ProducerKey = "doors.narrated"
        Parameters = Map.empty
        Schedule = "0 6 * * 1"
        RecipientUserIds = [ reader ]
        Format = TemplateFormat.Markdown
        Enabled = true
        LastRun = NeverRun
        CreatedBy = "operator"
        CreatedAt = DateTimeOffset.UtcNow
        Digest =
            Some {
                Sections = [ "s1" ]
                MaxCharacters = 10_000
                Further = []
            }
        TimeZone = None
        Audience = None
    }

    match! subscriptions.Save(scopeId, subscription) with
    | Error e -> return failtestf "the subscription must save: %s" e
    | Ok _ ->
        let context: JobContext = {
            JobId = Guid.NewGuid()
            ScopeId = scopeId
            Scope = scopeOf reading
            AccessContext = AccessContexts.forSubject (TeamMember("_system", scopeId))
            Attempt = 1
            Trigger = CronTrigger subscription.Schedule
            TriggerSource = ScheduledByCron
            ScheduledAt = DateTime.UtcNow
            RunningAt = DateTime.UtcNow
            Payload = ReportSubscriptionJobHandler.encodePayload subscription.Id
            DeadLetterDestination = None
        }

        let! outcome = (ReportSubscriptionJobHandler.create deps).Execute context

        match! subscriptions.Get(scopeId, subscription.Id) with
        | Some {
                   LastRun = RunSucceeded(_, objectKey, _, _)
               } ->
            let! stored = artefacts.Get(scopeId, objectKey)

            let file =
                match stored with
                | Ok(_, bytes) -> Encoding.UTF8.GetString bytes
                | Error e -> failtestf "the stored report: %A" e

            let email =
                match sink.Sent with
                | [ {
                        Notification = TransactionalEmail { Content = InlineEmail(_, body, _) }
                    } ] -> body
                | other -> failtestf "expected one inline e-mail, got %A" other

            return file, email
        | other -> return failtestf "the run must succeed (%A), got %A" outcome other
}

/// The chart export bundle: its disclosed document, and every series it drew.
let private exportBundle (reading: Reading) = async {
    let drawn = ConcurrentQueue<string>()

    let renderer: ChartArtifactRenderer = {
        MediaType = "image/svg+xml"
        Render =
            fun props ->
                drawn.Enqueue $"drawn: %A{Map.toList props}"
                [||]
    }

    let! bundle =
        match reading.Gate with
        | Some gate ->
            NarrativeExportBundle.createWithDisclosureGate
                (readerWording reading)
                gate
                reader
                renderer
                (scopeOf reading)
                reading.Document
        | None -> NarrativeExportBundle.create (readerWording reading) renderer reading.Document

    return String.concat "\n" (inFull bundle.Document :: List.ofSeq drawn), None
}

/// A scheduler that records what it is asked to schedule.
type private QueueingScheduler() =
    let scheduled = ConcurrentQueue<JobRegistration>()
    let jobId = Guid.NewGuid()
    member _.JobId = jobId
    member _.Scheduled = List.ofSeq scheduled

    interface IJobScheduler with
        member _.RegisterHandler(_, _) = ()
        member _.RegisterHandlerAsync(_, _) = async.Return(Ok())

        member this.Schedule(scope: ResolvedScope, registration: JobRegistration) =
            (this :> IJobScheduler).Schedule {
                registration with
                    ScopeId = scope.ScopeId
            }

        member _.Schedule registration =
            scheduled.Enqueue registration
            async.Return(Ok(ScheduleOutcome.Scheduled jobId))

        member _.Cancel(_, _) = async.Return(Ok())
        member _.Disable(_, _) = async.Return(Ok())
        member _.Enable(_, _) = async.Return(Ok())
        member _.Get(_, _) = async.Return None
        member _.ListJobsUnderKey(_, _, _) = async.Return []
        member _.ListJobs _ = async.Return []
        member _.GetRecentRuns(_, _, _) = async.Return []
        member _.TriggerOnce(_, _, _) = async.Return(Ok())
        member _.NotifyEventWritten(_, _, _) = async.Return()

/// A request signed in as the reader in the reading's scope, as the scope
/// middleware records it, with the background context's conversation stamp.
let private signedIn (services: IServiceProvider) (reading: Reading) : HttpContext =
    let ctx = DefaultHttpContext()
    ctx.RequestServices <- services
    AccessContexts.stampUserId ctx.Items reader
    AccessContexts.stampScope ctx.Items reading.Storage
    ScopeResolution.remember ctx reading.Storage |> ignore
    AccessContexts.stampSubject ctx.Items (TeamMember(reader, reading.Storage.ScopeId))
    AccessContexts.stampPermissions ctx.Items []
    ctx.Items[AIConsentDispatch.ItemsKeys.ConversationId] <- box (Guid.NewGuid())

    reading.AcceptLanguage
    |> Option.iter (fun header ->
        ctx.Request.Headers.AcceptLanguage <- Microsoft.Extensions.Primitives.StringValues header)

    ctx :> HttpContext

/// The reporting AI tool's `render_report` with the narrative as its
/// placeholder: in the turn, or deferred to its background job.
let private reportingTool (deferred: bool) (reading: Reading) = async {
    let rendered = ConcurrentQueue<byte[]>()
    let scheduler = QueueingScheduler()

    let storeBlob: ReportApiHandler.StoreBlob =
        fun _ bytes _ ->
            rendered.Enqueue bytes
            async.Return(Ok("reports/1", 1))

    let deps =
        let created =
            ReportingAIToolDeps.create templates (reading.Renderers()) storeBlob (fun key v -> $"/files/{key}?v={v}")

        if deferred then
            {
                created with
                    LongRender = {
                        LongRenderPolicy.defaults with
                            DeferredFormats = [ TemplateFormat.Markdown ]
                    }
            }
        else
            created

    let narratives = InMemoryNarrativeStore() :> INarrativeStore
    let s = ServiceCollection()
    s.AddSingleton<INarrativeStore>(narratives) |> ignore
    s.AddSingleton<IEventStore>(InMemoryEventStore.InMemoryEventStore()) |> ignore
    s.AddSingleton<INotificationChannel>(silentChannel) |> ignore
    s.AddSingleton<IJobScheduler>(scheduler) |> ignore
    withGate reading.Gate s
    reading.Deployment s
    let services = s.BuildServiceProvider() :> IServiceProvider

    let! id = narratives.Publish(reading.Storage.ScopeId, "Doors", None, reading.Document)

    let execute =
        tools deps |> List.find (fun (d, _) -> d.Name = RenderReportToolName) |> snd

    let! answer =
        execute
            (signedIn services reading)
            (sprintf """{"template_id":"%s","narrative_placeholder":"body","narrative_id":"%O"}""" templateId id)

    let root = (JsonDocument.Parse answer).RootElement

    if not deferred then
        match root.TryGetProperty "content" with
        | true, content -> return content.GetString(), None
        | _ -> return failtestf "the reporting tool must render in the turn, got %s" answer
    else
        let registration = scheduler.Scheduled |> List.exactlyOne

        let job: JobContext = {
            JobId = scheduler.JobId
            ScopeId = reading.Storage.ScopeId
            Scope = ResolvedScope.anonymous
            AccessContext = AccessContexts.forSubject (TeamMember(reader, reading.Storage.ScopeId))
            Attempt = 1
            Trigger = Manual
            TriggerSource = ScheduledManually(UserId reader)
            ScheduledAt = DateTime.UtcNow
            RunningAt = DateTime.UtcNow
            Payload = registration.Payload
            DeadLetterDestination = None
        }

        let! outcome = (renderJobHandler deps services).Execute job
        Expect.equal outcome Success "the render job succeeds"
        return Encoding.UTF8.GetString(Seq.exactlyOne rendered), None
}

let private audience (reading: Reading) : PublicationAudience = {
    Readers = [ "board-readers" ]
    PublishingScope = reading.Storage.ScopeId
}

let private publicationReader = {
    AccessContexts.forSubject (AuthenticatedUser reader) with
        TokenRoles = [ "board-readers" ]
        Admission = ToolUp.Platform.Auth.PrincipalAdmission.PublicationReader
}

/// The published page's read, over the services a deployment composed:
/// the latest narrative of the run, or the one stored under its id. A
/// publishing scope of `None` is one the page could not resolve.
let private pageRead (byId: bool) (publishing: ResolvedScope option) (reading: Reading) = async {
    let narratives = InMemoryNarrativeStore() :> INarrativeStore
    let s = ServiceCollection()
    s.AddSingleton<INarrativeStore>(narratives) |> ignore
    withGate reading.Gate s
    reading.Deployment s
    let services = s.BuildServiceProvider() :> IServiceProvider
    let tag = "run:doors"

    let! id = narratives.PublishTagged(reading.Storage.ScopeId, "Doors", None, reading.Document, [ tag ])

    let! outcome =
        if byId then
            PublicationRead.narrativeByIdIn
                services
                publishing
                (audience reading)
                "reports/by-id"
                tag
                (string id)
                publicationReader
                reading.AcceptLanguage
        else
            PublicationRead.latestNarrativeIn
                services
                publishing
                (audience reading)
                "reports/latest"
                tag
                publicationReader
                reading.AcceptLanguage

    match outcome with
    | PublicationNarrative.Served(_, document, withheld) ->
        return
            inFull document,
            Some(
                withheld
                |> List.map (fun (reference, verdict) -> reference, CitationDisclosure.markerRef verdict)
            )
    | other -> return failtestf "the page must serve the narrative, got %A" other
}

/// The assistant's narrative tools over the services a deployment composed:
/// what `tool` answered the reader about the narrative.
let private assistant (tool: string) (args: Guid -> string) (reading: Reading) = async {
    let narratives = InMemoryNarrativeStore() :> INarrativeStore
    let s = ServiceCollection()
    s.AddSingleton<INarrativeStore>(narratives) |> ignore
    withGate reading.Gate s
    reading.Deployment s
    let services = s.BuildServiceProvider() :> IServiceProvider

    let! id = narratives.Publish(reading.Storage.ScopeId, "Doors", None, reading.Document)

    let found =
        NarrativeTools.builtInTools |> List.find (fun t -> t.Definition.Name = tool)

    let! json = found.Execute (signedIn services reading) (args id)
    return (JsonDocument.Parse json).RootElement.Clone(), id
}

let private assistantRead (tool: string) (args: Guid -> string) (reading: Reading) = async {
    let! answer, _ = assistant tool args reading

    let typed = [
        for entry in answer.GetProperty("withheld").EnumerateArray() do
            entry.GetProperty("reference").GetString(), entry.GetProperty("policyRef").GetString()
    ]

    return answer.GetProperty("markdown").GetString(), Some typed
}

/// Whether `list_narratives` lists the narrative for the reader.
let private listed (reading: Reading) : bool =
    let answer, id =
        assistant "list_narratives" (fun _ -> "{}") reading |> Async.RunSynchronously

    [ for entry in answer.EnumerateArray() -> entry.GetProperty("Id").GetGuid() ]
    |> List.contains id

/// Every read-time door a narrative leaves by, in the order the family runs
/// them.
let private doors: Door list = [
    {
        Name = "the report API"
        Surfaces = [ FactExport ]
        CarriesNote = true
        ReadsLocale = true
        Charts = WithStructuralRenderer
        Read = reportApi
    }
    {
        Name = "the scheduled report's file"
        Surfaces = [ FactExport; FactEmail ]
        CarriesNote = true
        ReadsLocale = false
        Charts = WithStructuralRenderer
        Read =
            fun reading -> async {
                let! file, _ = scheduledRun reading
                return file, None
            }
    }
    {
        Name = "the scheduled report's e-mail digest"
        Surfaces = [ FactExport; FactEmail ]
        CarriesNote = false
        ReadsLocale = false
        Charts = Never
        Read =
            fun reading -> async {
                let! _, email = scheduledRun reading
                return email, None
            }
    }
    {
        Name = "the chart export bundle"
        Surfaces = [ FactExport ]
        CarriesNote = true
        ReadsLocale = true
        Charts = Always
        Read = exportBundle
    }
    {
        Name = "the reporting AI tool, in the turn"
        Surfaces = [ FactExport ]
        CarriesNote = true
        ReadsLocale = true
        Charts = WithStructuralRenderer
        Read = reportingTool false
    }
    {
        Name = "the reporting AI tool, as a background job"
        Surfaces = [ FactExport ]
        CarriesNote = true
        ReadsLocale = true
        Charts = WithStructuralRenderer
        Read = reportingTool true
    }
    {
        Name = "the published page, latest"
        Surfaces = [ FactNarrativePublication ]
        CarriesNote = true
        ReadsLocale = true
        Charts = Always
        Read = fun reading -> pageRead false (Some(scopeOf reading)) reading
    }
    {
        Name = "the published page, by id"
        Surfaces = [ FactNarrativePublication ]
        CarriesNote = true
        ReadsLocale = true
        Charts = Always
        Read = fun reading -> pageRead true (Some(scopeOf reading)) reading
    }
    {
        Name = "the assistant's get_narrative"
        Surfaces = [ FactToolResult ]
        CarriesNote = true
        ReadsLocale = true
        Charts = Never
        Read = assistantRead "get_narrative" (sprintf """{"id":"%O"}""")
    }
    {
        Name = "the assistant's get_narrative_section"
        Surfaces = [ FactToolResult ]
        CarriesNote = true
        ReadsLocale = true
        Charts = Never
        Read = assistantRead "get_narrative_section" (sprintf """{"id":"%O","sectionId":"s1"}""")
    }
]

/// The number of doors the family runs. A door added to the platform is added
/// to `doors` and this number moves with it.
let private DoorCount = 10

// ─── Running the family and comparing ───────────────────────────────

/// What one door served, and what its gate was asked.
type private Run = {
    Door: string
    Surfaces: FactEgressSurface list
    CarriesNote: bool
    Observed: Observation
    Typed: (string * string) list option
    Asked: (string * FactEgressSurface) list
}

/// Run `figures` as one narrative through every door, each over a gate
/// `composed` builds for it.
let private runFamily (composed: Composed) (storage: StorageScope) (figures: Figure list) : Run list = [
    for door in doors do
        let asked = ConcurrentQueue()

        let gate =
            match composed with
            | NoGate -> None
            | Preset restricted -> Some(recording asked (preset restricted))
            | Real gate -> Some(recording asked gate)

        let reading = readingOf (narrativeOf figures) storage gate

        let served, typed = door.Read reading |> Async.RunSynchronously

        {
            Door = door.Name
            Surfaces = door.Surfaces
            CarriesNote = door.CarriesNote
            Observed = observe figures served
            Typed = typed
            Asked = List.ofSeq asked
        }
]

/// Where each run departs from `expected`, one line per departure: a figure
/// served, marked or lost otherwise than expected; a note naming other
/// entries (a door whose surface carries no note names none); typed entries
/// that disagree with the note; a gate asked for another reader, or at
/// surfaces other than the door's. Empty: every door agrees.
let private disagreements (expected: Observation) (runs: Run list) : string list = [
    for run in runs do
        if run.Observed.Figures <> expected.Figures then
            $"{run.Door} served %A{run.Observed.Figures}, expected %A{expected.Figures}"

        let named = if run.CarriesNote then expected.Named else []

        if run.Observed.Named <> named then
            $"{run.Door} named %A{run.Observed.Named}, expected %A{named}"

        match run.Typed with
        | Some typed when List.sort typed <> run.Observed.Named ->
            $"{run.Door} carried typed entries %A{typed} beside a note naming %A{run.Observed.Named}"
        | _ -> ()

        for principal, _ in run.Asked do
            if principal <> reader then
                $"{run.Door} asked its gate for {principal}, expected {reader}"

        let surfaces = run.Asked |> List.map snd |> Set.ofList

        if not surfaces.IsEmpty && surfaces <> Set.ofList run.Surfaces then
            $"{run.Door} asked its gate at %A{Set.toList surfaces}, expected %A{run.Surfaces}"
]

/// Run the family and expect every door to agree with `expected`.
let private expectAgreement
    (composed: Composed)
    (storage: StorageScope)
    (figures: Figure list)
    (expected: Observation)
    =
    let runs = runFamily composed storage figures
    Expect.equal runs.Length DoorCount "the family ran every door"
    Expect.equal (disagreements expected runs) [] "every door withholds the same citations, naming the same policies"
    runs

let private expected (figures: (string * Shown) list) (named: (string * string) list) : Observation = {
    Figures = Map.ofList figures
    Named = List.sort named
}

// ─── The four cases, under a preset gate ────────────────────────────

let private presetScope = storageFor "team-doors"

let private policy = "policy-board-only"

let private factRef = "fact-revenue-q1"
let private calcRef = "calc:margin@1/abc"
let private viewRef = "view:sales@1/total"

/// A cleared Fact, a cleared calculation, a view point the gate restricts
/// and a figure citing nothing.
let private mixed: Figure list = [
    {
        Label = "alpha"
        Value = "1,101"
        Reference = Some factRef
    }
    {
        Label = "bravo"
        Value = "2,202"
        Reference = Some calcRef
    }
    {
        Label = "charlie"
        Value = "3,303"
        Reference = Some viewRef
    }
    {
        Label = "delta"
        Value = "4,404"
        Reference = None
    }
]

let private uncited: Figure list =
    mixed |> List.map (fun f -> { f with Reference = None })

let private caseTests =
    testList "the four cases" [
        test "one refused citation among cleared ones is withheld and named alike at every door" {
            let runs =
                expectAgreement
                    (Preset(Map.ofList [ viewRef, policy ]))
                    presetScope
                    mixed
                    (expected [ "alpha", Served; "bravo", Served; "charlie", Marked policy; "delta", Served ] [
                        viewRef, policy
                    ])

            for run in runs do
                Expect.isNonEmpty run.Asked $"{run.Door} asked its gate"

            Expect.isTrue
                (listed (readingOf (narrativeOf mixed) presetScope (Some(preset (Map.ofList [ viewRef, policy ])))))
                "list_narratives lists the narrative whatever it withholds"
        }

        test "every citation cleared is served alike at every door, with no note" {
            expectAgreement
                (Preset Map.empty)
                presetScope
                mixed
                (expected [ "alpha", Served; "bravo", Served; "charlie", Served; "delta", Served ] [])
            |> ignore
        }

        test "a narrative citing nothing is served as written at every door, and no gate is asked" {
            let runs =
                expectAgreement
                    (Preset(Map.ofList [ viewRef, policy ]))
                    presetScope
                    uncited
                    (expected [ "alpha", Served; "bravo", Served; "charlie", Served; "delta", Served ] [])

            for run in runs do
                Expect.isEmpty run.Asked $"{run.Door} asked no gate about a narrative citing nothing"
        }

        test "with no gate composed every door withholds every citation under no-disclosure-gate" {
            let none = FactDisclosureVerdict.NoDisclosureGateRef

            expectAgreement
                NoGate
                presetScope
                mixed
                (expected [
                    "alpha", Marked none
                    "bravo", Marked none
                    "charlie", Marked none
                    "delta", Served
                ] [ factRef, none; calcRef, none; viewRef, none ])
            |> ignore

            Expect.isTrue
                (listed (readingOf (narrativeOf mixed) presetScope None))
                "list_narratives lists it with no gate composed"
        }

        test
            "a page whose publishing scope does not resolve serves the narrative, every citation withheld as unresolved" {
            let reading = readingOf (narrativeOf mixed) presetScope (Some(preset Map.empty))

            for byId in [ false; true ] do
                let served, typed = pageRead byId None reading |> Async.RunSynchronously
                let observed = observe mixed served

                Expect.equal
                    observed
                    (expected [
                        "alpha", Marked "unresolved"
                        "bravo", Marked "unresolved"
                        "charlie", Marked "unresolved"
                        "delta", Served
                    ] [ factRef, "unresolved"; calcRef, "unresolved"; viewRef, "unresolved" ])
                    $"the page (by id: {byId}) is served, each citation withheld and named"

                Expect.equal (typed |> Option.map List.sort) (Some observed.Named) "its typed entries say the same"
        }
    ]

// ─── Charts ─────────────────────────────────────────────────────────

/// One chart drawing from a cleared and a restricted reference, one, nested in
/// a card, from the restricted reference alone, and one from the cleared
/// reference alone.
let private charted: NarrativeDocument =
    let chart (points: (string * float) list) (references: string list) =
        match NarrativeFromData.chart NarrativeFromData.Line (Some "Revenue") points with
        | Component(name, props) ->
            Component(name, props.Add(NarrativeFacts.FactRefsProp, String.concat "," references))
        | other -> failtestf "expected a chart, got %A" other

    let document = narrativeOf mixed

    {
        document with
            Sections =
                document.Sections
                |> List.map (fun section -> {
                    section with
                        Elements =
                            section.Elements
                            @ [
                                chart [ "Jan", 4417.0; "Feb", 5528.0 ] [ factRef; viewRef ]
                                Card {
                                    Heading = None
                                    Image = None
                                    Body = [ chart [ "Mar", 6639.0 ] [ viewRef ] ]
                                }
                                chart [ "Apr", 7741.0 ] [ factRef ]
                            ]
                })
    }

let private chartTests =
    testList "a chart" [
        for name, structural in
            [
                "reports rendered from their text", false
                "reports rendered from the narrative", true
            ] do
            test $"no value of a chart bound to a withheld reference leaves by any door ({name})" {
                let renderers () =
                    let registry = ReportingCompose.buildDefaultRegistry ()

                    if structural then
                        registry |> ReportingCompose.withRenderer structuralRenderer
                    else
                        registry

                let carries (door: Door) =
                    match door.Charts with
                    | Always -> true
                    | WithStructuralRenderer -> structural
                    | Never -> false

                let read (restricted: Map<string, string>) = [
                    for door in doors do
                        let served, _ =
                            door.Read {
                                readingOf charted presetScope (Some(preset restricted)) with
                                    Renderers = renderers
                            }
                            |> Async.RunSynchronously

                        door, plain served
                ]

                let withheld = read (Map.ofList [ viewRef, policy ])
                Expect.equal withheld.Length DoorCount "every door was read"

                let leaks = [
                    for door, served in withheld do
                        for value in [ "4417"; "5528"; "6639" ] do
                            if served.Contains value then
                                door.Name, value
                ]

                Expect.equal leaks [] "no door serves a withheld value"

                // The falsifier: with every reference cleared, the doors that
                // carry a chart do serve these values.
                for door, served in read Map.empty do
                    for value in [ "4417"; "5528"; "6639"; "7741" ] do
                        Expect.equal
                            (served.Contains value)
                            (carries door)
                            $"{door.Name}, every reference cleared, serves {value} only where it carries charts"

                for door, served in withheld do
                    if carries door then
                        Expect.stringContains served "7741" $"{door.Name} still serves the cleared chart"

                        Expect.stringContains
                            served
                            $"{NarrativeFacts.WithheldProp}: {NarrativeFacts.notDisclosableMarker policy}"
                            $"{door.Name} serves the withheld charts with the marker"
            }
    ]

// ─── The real composed gate ─────────────────────────────────────────

/// The citation gate a deployment composes over the view world: the fact
/// tier's grounding gate judging every kind `ViewRegistry.withCitations`
/// registered.
let private composedOver (vw: Views.ViewWorld) : ICitationDisclosureGate =
    let provider =
        (Views.servicesOf vw (ViewRegistry.withCitations vw.Views (Views.enabledApp ()))).BuildServiceProvider()

    let kinds = provider.GetServices<ICitableReferenceKind>() |> List.ofSeq
    Expect.equal (kinds |> List.map _.Kind) [ ViewCitation.ReferenceKind ] "the view kind is composed"

    match Views.gateOf vw kinds with
    | :? ICitationDisclosureGate as gate -> gate
    | other -> failtestf "the grounding gate must judge citations, got %s" (other.GetType().Name)

/// A view point a page drew, cited by the reference it mints, and a figure
/// citing nothing.
let private viewFigures (vw: Views.ViewWorld) : Figure list * string =
    let reference, point = Views.minted vw "trade_revenue" "revenue" "s2" 1

    [
        {
            Label = "alpha"
            Value = Option.get point.Rendering
            Reference = Some reference
        }
        {
            Label = "delta"
            Value = "4,404"
            Reference = None
        }
    ],
    reference

let private viewStorage (vw: Views.ViewWorld) = storageFor vw.World.Scope.ScopeId

let private realGateTests =
    testList "a view citation judged by the real composed gate" [
        test "is served to a reader the gate admits, at every door" {
            let vw = Views.viewWorld ()
            let figures, _ = viewFigures vw

            expectAgreement
                (Real(composedOver vw))
                (viewStorage vw)
                figures
                (expected [ "alpha", Served; "delta", Served ] [])
            |> ignore
        }

        test "is withheld and named for a reader the gate refuses, at every door" {
            let vw = Views.viewWorld ()
            let figures, reference = viewFigures vw
            vw.World.Gate.Deny [ Views.factIdOf vw "s2" 1 ]

            expectAgreement
                (Real(composedOver vw))
                (viewStorage vw)
                figures
                (expected [ "alpha", Marked "trade-figures"; "delta", Served ] [ reference, "trade-figures" ])
            |> ignore
        }

        test "a view the registry does not declare is withheld at every door" {
            let vw = Views.viewWorld ()
            let undeclared = Views.handWritten.Replace("trade_revenue@", "trade_missing@")

            let figures = [
                {
                    Label = "alpha"
                    Value = "9,909"
                    Reference = Some undeclared
                }
            ]

            expectAgreement
                (Real(composedOver vw))
                (viewStorage vw)
                figures
                (expected [ "alpha", Marked "unresolved" ] [ undeclared, "unresolved" ])
            |> ignore
        }

        test "with no view kind composed a view citation is withheld naming the missing resolver, at every door" {
            let vw = Views.viewWorld ()
            let figures, reference = viewFigures vw
            let gate = Views.gateOf vw [] :?> ICitationDisclosureGate

            expectAgreement
                (Real gate)
                (viewStorage vw)
                figures
                (expected [ "alpha", Marked "no-resolver:view"; "delta", Served ] [ reference, "no-resolver:view" ])
            |> ignore
        }
    ]

// ─── Non-vacuity ────────────────────────────────────────────────────

let private nonVacuityTests =
    testList "the comparison is not vacuous" [
        test "one door departing from the rule is named, whichever door it is" {
            let refused =
                expected [ "alpha", Served; "bravo", Served; "charlie", Marked policy; "delta", Served ] [
                    viewRef, policy
                ]

            let runs = runFamily (Preset(Map.ofList [ viewRef, policy ])) presetScope mixed

            Expect.equal (disagreements refused runs) [] "the family agrees as run"

            // Each door in turn serves the refused figure, names another
            // policy, drops its note entry, or is asked at another surface.
            let departures: (string * (Run -> Run)) list = [
                "serves the refused value",
                fun run -> {
                    run with
                        Observed = {
                            run.Observed with
                                Figures = run.Observed.Figures.Add("charlie", Served)
                        }
                }
                "names another policy",
                fun run -> {
                    run with
                        Observed = {
                            run.Observed with
                                Figures = run.Observed.Figures.Add("charlie", Marked "another-policy")
                        }
                }
                "drops the reference from its note",
                fun run -> {
                    run with
                        Observed = { run.Observed with Named = [] }
                        Typed = run.Typed |> Option.map (fun _ -> [])
                }
                "asks its gate at another surface",
                fun run -> {
                    run with
                        Asked = (reader, FactWebhook) :: run.Asked
                }
            ]

            for index in 0 .. runs.Length - 1 do
                for what, depart in departures do
                    let departed =
                        runs |> List.mapi (fun i run -> if i = index then depart run else run)

                    let found = disagreements refused departed
                    let door = runs[index].Door

                    if what = "drops the reference from its note" && not runs[index].CarriesNote then
                        // A door whose surface carries no note is held to naming none.
                        Expect.isEmpty found $"{door} carries no note to drop from"
                    else
                        Expect.isNonEmpty found $"{door} {what}: the comparison turns red"

                        Expect.all
                            found
                            (fun line -> line.StartsWith(door + " "))
                            $"{door} {what}: it names that door alone"
        }
    ]

// ─── The notes' wording ─────────────────────────────────────────────

let private secretRef = "fact-secret"
let private costRef = "fact-cost-q1"
let private headRef = "fact-revenue-q1-r2"

/// A Fact the gate clears and that has been restated, a Fact cleared and
/// restated with no head to name, a view point and a Fact the gate restricts,
/// and a figure citing nothing.
let private noted: Figure list = [
    {
        Label = "alpha"
        Value = "1,101"
        Reference = Some factRef
    }
    {
        Label = "echo"
        Value = "5,505"
        Reference = Some costRef
    }
    {
        Label = "charlie"
        Value = "3,303"
        Reference = Some viewRef
    }
    {
        Label = "foxtrot"
        Value = "6,606"
        Reference = Some secretRef
    }
    {
        Label = "delta"
        Value = "4,404"
        Reference = None
    }
]

let private restricting = Map.ofList [ viewRef, policy; secretRef, policy ]

/// The fact tier's lineage-head read reporting `factRef` restated by
/// `headRef` and `costRef` restated with no head to name.
let private restating =
    { new IFactLineageHeads with
        member _.Superseded(_, factIds) =
            Map.ofList [ factRef, Some headRef; costRef, None ]
            |> Map.filter (fun id _ -> List.contains id factIds)
            |> async.Return
    }

/// The heading and the line of each callout of the section `id` of
/// `document`, or `None` when it has no such section.
let private noteOf (id: string) (document: NarrativeDocument) : (string * string list) option =
    document.Sections
    |> List.tryFind (fun section -> section.Id = id)
    |> Option.map (fun section ->
        section.Heading,
        section.Elements
        |> List.collect (function
            | Callout(_, spans) -> [
                spans
                |> List.map (function
                    | InlineSpan.Text text -> text
                    | other -> failtestf "a note line is text, got %A" other)
                |> String.concat ""
              ]
            | _ -> []))

/// The value each `Metric` span of `document` states, by its label.
let private statedValues (document: NarrativeDocument) : Map<string, string> =
    document.Sections
    |> List.collect _.Elements
    |> List.collect (function
        | Paragraph spans ->
            spans
            |> List.choose (function
                | Metric(label, value, _) -> Some(label, value)
                | _ -> None)
        | _ -> [])
    |> Map.ofList

/// The English the notes are written in, pinned before the wording moved.
let private englishWithheld =
    "Withheld values",
    [
        $"Citation {viewRef} — computed, but not disclosable under policy {policy}."
        $"Fact {secretRef} — computed, but not disclosable under policy {policy}."
    ]

let private englishRestated =
    "Restated figures",
    [
        $"Fact {factRef} has since been restated; the current figure is Fact {headRef}."
        $"Fact {costRef} has since been restated."
    ]

/// The French the SDK seeds the notes in.
let private frenchWithheld =
    "Valeurs retenues",
    [
        $"Citation {viewRef} — calculée, mais non divulgable selon la politique {policy}."
        $"Fait {secretRef} — calculé, mais non divulgable selon la politique {policy}."
    ]

let private frenchRestated =
    "Chiffres retraités",
    [
        $"Le fait {factRef} a depuis été retraité ; le chiffre actuel est le fait {headRef}."
        $"Le fait {costRef} a depuis été retraité."
    ]

/// A deployment's own third locale, German, the SDK does not seed. Its
/// wording places the values in another order than the English does.
let private german: Translations =
    let de text =
        Map.ofList [ LocaleCode.create "de", text ]

    Map.ofList [
        "sdk.narrative.withheld.heading", de "Zurückgehaltene Werte"
        "sdk.narrative.withheld.fact", de "Nach Richtlinie {policy} nicht offenlegbar: Fakt {reference}."
        "sdk.narrative.withheld.citation", de "Nach Richtlinie {policy} nicht offenlegbar: Zitat {reference}."
        "sdk.narrative.restated.marker", de " (neu angegeben)"
        "sdk.narrative.restated.heading", de "Neu angegebene Zahlen"
        "sdk.narrative.restated.withHead", de "Aktuell ist Fakt {head}; Fakt {fact} wurde inzwischen neu angegeben."
        "sdk.narrative.restated.noHead", de "Fakt {fact} wurde inzwischen neu angegeben."
    ]

let private germanWithheld =
    "Zurückgehaltene Werte",
    [
        $"Nach Richtlinie {policy} nicht offenlegbar: Fakt {secretRef}."
        $"Nach Richtlinie {policy} nicht offenlegbar: Zitat {viewRef}."
    ]

let private germanRestated =
    "Neu angegebene Zahlen",
    [
        $"Aktuell ist Fakt {headRef}; Fakt {factRef} wurde inzwischen neu angegeben."
        $"Fakt {costRef} wurde inzwischen neu angegeben."
    ]

/// A deployment composing its German over the SDK's seed.
let private composingGerman (s: IServiceCollection) =
    s.AddSingleton<DeploymentTranslations>(DeploymentTranslations.over german)
    |> ignore

/// A deployment whose default locale is French.
let private defaultingToFrench (s: IServiceCollection) =
    s.AddSingleton<ILocaleResolver>(ToolUp.Platform.Config.LocaleResolver.DefaultLocaleResolver LocaleCode.fr)
    |> ignore

/// A deployment composing the fact tier's lineage heads.
let private restatingHeads (s: IServiceCollection) =
    s.AddSingleton<IFactLineageHeads>(restating) |> ignore

/// A reading of `noted` under the gate restricting it, by a reader asking
/// for `acceptLanguage`, of a deployment composing `deployment`.
let private notedReading (acceptLanguage: string option) (deployment: IServiceCollection -> unit) = {
    readingOf (narrativeOf noted) presetScope (Some(preset restricting)) with
        AcceptLanguage = acceptLanguage
        Deployment = deployment
}

/// The published page's read of `noted` with the lineage heads composed, by
/// a reader asking for `acceptLanguage`, of a deployment that composes
/// `deployment` besides: the document it served.
let private servedNoted (acceptLanguage: string option) (deployment: IServiceCollection -> unit) : NarrativeDocument =
    let reading =
        notedReading acceptLanguage (fun s ->
            restatingHeads s
            deployment s)

    let narratives = InMemoryNarrativeStore() :> INarrativeStore
    let s = ServiceCollection()
    s.AddSingleton<INarrativeStore>(narratives) |> ignore
    withGate reading.Gate s
    reading.Deployment s
    let services = s.BuildServiceProvider() :> IServiceProvider
    let tag = "run:doors"

    narratives.PublishTagged(reading.Storage.ScopeId, "Doors", None, reading.Document, [ tag ])
    |> Async.RunSynchronously
    |> ignore

    match
        PublicationRead.latestNarrativeIn
            services
            (Some(scopeOf reading))
            (audience reading)
            "reports/latest"
            tag
            publicationReader
            reading.AcceptLanguage
        |> Async.RunSynchronously
    with
    | PublicationNarrative.Served(_, document, _) -> document
    | other -> failtestf "the page must serve the narrative, got %A" other

/// A declared publication page's read of `noted`, made while a request
/// asking for `acceptLanguage` is being served (the platform's
/// `IHttpContextAccessor` holding it): the document the page serves.
let private declaredPageNoted (acceptLanguage: string option) : NarrativeDocument =
    let reading = notedReading acceptLanguage ignore
    let narratives = InMemoryNarrativeStore() :> INarrativeStore
    let s = ServiceCollection()
    s.AddSingleton<INarrativeStore>(narratives) |> ignore
    withGate reading.Gate s
    let request = DefaultHttpContext()

    acceptLanguage
    |> Option.iter (fun header ->
        request.Request.Headers.AcceptLanguage <- Microsoft.Extensions.Primitives.StringValues header)

    s.AddSingleton<IHttpContextAccessor>(HttpContextAccessor(HttpContext = request))
    |> ignore

    let services = s.BuildServiceProvider() :> IServiceProvider

    narratives.PublishTagged(
        reading.Storage.ScopeId,
        "Doors",
        None,
        reading.Document,
        GroundedNarrativeTags.published "doors" [] None
    )
    |> Async.RunSynchronously
    |> ignore

    let principals =
        DeclaredPrincipalResolver(
            ToolUp.Platform.Testing.Fakes.TestSubjectResolver(AuthenticatedUser "svc-publisher"),
            fun _ -> Some reading.Storage
        )

    let served: ServedNarrative = {
        Run = "doors"
        Capture = None
        Body = fun _ document -> Narrative document
        PublishingPrincipal = Some "svc-publisher"
        Listing = None
    }

    match
        DeclaredPages.narrativeReadIn
            ServerConfig.defaults
            (ConsoleLogger.ConsoleLogger() :> ILogger)
            (Some principals)
            (Some narratives)
            services
            served
            None
            (PageAudience.Publication(audience reading))
            "reports/latest"
            publicationReader
        |> Async.RunSynchronously
    with
    | Some document -> document
    | None -> failtest "the declared page must serve the narrative"

/// `note` with its lines sorted, to compare a section against a wording.
let private sorted (heading: string, lines: string list) = heading, List.sort lines

/// Where a door carrying the note departs from its wording when `noted` is
/// read by a reader asking for `acceptLanguage` of a deployment composing
/// `deployment`: a door reading its reader's locale is expected to word the
/// note as `reader`, a door reading for no reader as `deployed`. A line is
/// missing, or a line of another wording in `others` is present. Empty:
/// every door words its note alike.
let private wordingDisagreements
    (acceptLanguage: string option)
    (deployment: IServiceCollection -> unit)
    (reader: string * string list)
    (deployed: string * string list)
    (others: (string * string list) list)
    : string list =
    [
        for door in doors |> List.filter _.CarriesNote do
            let served, _ =
                door.Read(notedReading acceptLanguage deployment) |> Async.RunSynchronously

            let text = plain served
            let heading, lines = if door.ReadsLocale then reader else deployed

            for line in heading :: lines do
                if not (text.Contains line) then
                    $"{door.Name} did not write \"{line}\""

            for otherHeading, otherLines in others do
                if (otherHeading, otherLines) <> (heading, lines) then
                    for line in otherLines do
                        if text.Contains line then
                            $"{door.Name} wrote \"{line}\" of another wording"
    ]

let private wordingTests =
    testList "the notes' wording" [
        test "the English the notes are written in is today's, byte for byte" {
            let document = servedNoted None ignore

            Expect.equal
                (noteOf "withheld-values" document |> Option.map sorted)
                (Some(sorted englishWithheld))
                "the withheld-values note"

            Expect.equal
                (noteOf "restated-figures" document |> Option.map sorted)
                (Some(sorted englishRestated))
                "the restated-figures note"

            Expect.equal (statedValues document).["alpha"] "1,101 (restated)" "the restated marker"
        }

        test "the seed's English withheld line is the disclosure verdict's refusal" {
            let line key reference =
                NarrativeNoteWording.text
                    {
                        Translations = DeploymentTranslations.sdk.Translations
                        Locale = LocaleCode.en
                        Fallback = LocaleCode.en
                    }
                    key
                    [ "reference", reference; "policy", policy ]

            Expect.equal
                (line "sdk.narrative.withheld.fact" secretRef)
                $"Fact {secretRef} — {FactDisclosureVerdict.refusalText policy}."
                "the Fact line embeds the refusal unchanged"

            Expect.equal
                (line "sdk.narrative.withheld.citation" viewRef)
                $"Citation {viewRef} — {FactDisclosureVerdict.refusalText policy}."
                "the Citation line embeds the refusal unchanged"
        }

        test "every door words the withheld note in its reader's locale, English and French alike" {
            let wordings = [ englishWithheld; frenchWithheld ]

            for header, wording in [ "en-GB", englishWithheld; "fr-FR,fr;q=0.9", frenchWithheld ] do
                Expect.equal
                    (wordingDisagreements (Some header) ignore wording englishWithheld wordings)
                    []
                    $"every door reading for a reader asking for {header} words its note alike"
        }

        test "the declared page words the withheld note in the locale of the request it serves" {
            for header, wording in [ Some "fr-FR", frenchWithheld; None, englishWithheld ] do
                Expect.equal
                    (noteOf "withheld-values" (declaredPageNoted header) |> Option.map sorted)
                    (Some(sorted wording))
                    $"the declared page's note for %A{header}"
        }

        test "the page words the restated note and its marker in its reader's locale" {
            for header, wording, marker in
                [ "en", englishRestated, " (restated)"; "fr-CA", frenchRestated, " (retraité)" ] do
                let document = servedNoted (Some header) ignore

                Expect.equal
                    (noteOf "restated-figures" document |> Option.map sorted)
                    (Some(sorted wording))
                    $"the restated-figures note for {header}"

                Expect.equal (statedValues document).["alpha"] ("1,101" + marker) $"the marker for {header}"
        }

        test "a read carrying no locale reads the deployment's default locale's wording, at every door" {
            Expect.equal
                (wordingDisagreements None defaultingToFrench frenchWithheld frenchWithheld [ englishWithheld ])
                []
                "a deployment defaulting to French words every door's note in French"

            Expect.equal
                (wordingDisagreements None ignore englishWithheld englishWithheld [ frenchWithheld ])
                []
                "the SDK's default locale is English"

            let document = servedNoted None defaultingToFrench

            Expect.equal
                (noteOf "restated-figures" document |> Option.map sorted)
                (Some(sorted frenchRestated))
                "the page's restated note, in the deployment's default locale"
        }

        test "a deployment's own third-locale wording reaches the note at every door" {
            Expect.equal
                (wordingDisagreements (Some "de-DE") composingGerman germanWithheld englishWithheld [
                    englishWithheld
                    frenchWithheld
                    germanWithheld
                ])
                []
                "a door reading for a German reader words its note in the deployment's German"

            let document = servedNoted (Some "de") composingGerman

            Expect.equal
                (noteOf "restated-figures" document |> Option.map sorted)
                (Some(sorted germanRestated))
                "the page's restated note, in the deployment's German, its values reordered"

            Expect.equal (statedValues document).["alpha"] "1,101 (neu angegeben)" "the deployment's marker"
        }

        test "a locale the catalogue does not word falls back to the deployment's default locale, never blank" {
            Expect.equal
                (wordingDisagreements (Some "es-ES") ignore englishWithheld englishWithheld [ frenchWithheld ])
                []
                "an unworded locale reads the English"

            Expect.equal
                (wordingDisagreements (Some "es-ES") defaultingToFrench frenchWithheld frenchWithheld [
                    englishWithheld
                ])
                []
                "an unworded locale reads the deployment's default locale"

            let partial: Translations =
                Map.ofList [
                    "sdk.narrative.restated.heading", Map.ofList [ LocaleCode.create "de", "Neu angegeben" ]
                ]

            let document =
                servedNoted (Some "de") (fun s ->
                    s.AddSingleton<DeploymentTranslations>(DeploymentTranslations.over partial)
                    |> ignore)

            Expect.equal
                (noteOf "restated-figures" document |> Option.map sorted)
                (Some(sorted ("Neu angegeben", snd englishRestated)))
                "a key the deployment's locale does not word reads the default locale's line"
        }

        test "what is withheld and flagged, the section ids and the inline marker do not move with the locale" {
            let shape (document: NarrativeDocument) =
                document.Sections |> List.map _.Id,
                (noteOf "withheld-values" document |> Option.map (snd >> List.length)),
                (noteOf "restated-figures" document |> Option.map (snd >> List.length))

            let english = servedNoted None ignore

            for header in [ "fr"; "de" ] do
                let other = servedNoted (Some header) composingGerman
                Expect.equal (shape other) (shape english) $"the sections and notes for {header}"

                let withheldValues (document: NarrativeDocument) =
                    statedValues document
                    |> Map.filter (fun label _ -> label = "charlie" || label = "foxtrot")

                Expect.equal
                    (withheldValues other)
                    (withheldValues english)
                    $"the inline marker replacing a withheld value for {header}"
        }

        test "the locale the notes read in is one the translations hold, and none for the default's wording" {
            let wordedIn (deployment: IServiceCollection -> unit) (header: string option) =
                let services = ServiceCollection()
                deployment services

                NarrativeNoteWording.forReader (services.BuildServiceProvider()) (AccessContexts.user reader) header
                |> NarrativeNoteWording.wordedIn

            let partial: Translations =
                Map.ofList [
                    "sdk.narrative.restated.heading", Map.ofList [ LocaleCode.create "de", "Neu angegeben" ]
                ]

            let expectations = [
                ignore, None, None, "no header"
                ignore, Some "en-GB,en;q=0.9", None, "the default locale's regional variant"
                ignore, Some "xx-YY", None, "a made-up locale"
                ignore, Some "es-ES", None, "a locale the translations do not word"
                ignore, Some "fr-CA", Some "fr", "a French variant reads the French table"
                ignore, Some "FR", Some "fr", "the table's spelling, not the header's"
                composingGerman, Some "de-AT", Some "de", "a deployment's own third locale"
                defaultingToFrench, Some "fr", None, "the default locale where that is French"
                defaultingToFrench, Some "en", Some "en", "English where the default is French"
            ]

            for deployment, header, expected, label in expectations do
                Expect.equal (wordedIn deployment header) expected label

            let partly =
                wordedIn
                    (fun s ->
                        s.AddSingleton<DeploymentTranslations>(DeploymentTranslations.over partial)
                        |> ignore)
                    (Some "de")

            match partly with
            | Some keyed ->
                let locales = keyed.Split ','
                Expect.contains locales "de" "the key the deployment words in German"
                Expect.contains locales "en" "the keys it does not, in the default locale"
            | None -> failtest "a partly German wording is not the default's"
        }
    ]

let tests =
    testList "Every narrative door withholds and names alike" [
        caseTests
        chartTests
        realGateTests
        nonVacuityTests
        wordingTests
    ]